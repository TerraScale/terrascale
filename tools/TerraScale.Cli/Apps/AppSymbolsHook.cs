using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale;

namespace TerraScale.Cli.Apps;

internal sealed record DiscoveredSymbol(string Kind, string Target, string FullPath, string Sha256, long Bytes);

internal sealed record UploadedReleaseSymbol(string Kind, string Target, string Sha256, long Bytes);

internal static class AppSymbolsHook
{
    private const long MaxSymbolFileBytes = 32 * 1024 * 1024;
    private const long MaxSymbolBundleBytes = 64 * 1024 * 1024;
    private const int MaxSymbolsPerRelease = 64;

    private static readonly Lock PendingGate = new();
    private static readonly Dictionary<string, IReadOnlyList<UploadedReleaseSymbol>> Pending = new(StringComparer.Ordinal);

    internal static WasmStripOutput? ExtractAndStripWasm(string modulePath, string workDir) =>
        AppWasmSymbols.ExtractAndStrip(modulePath, workDir);

    internal static async ValueTask<List<DiscoveredSymbol>> DiscoverSymbolsAsync(
        string projectDirectory,
        string modulePath,
        string? wasmSymPath,
        string? assetsDirectory,
        CancellationToken ct)
    {
        var found = new List<DiscoveredSymbol>();
        var seen = new HashSet<(string Kind, string Target)>();
        long totalBytes = 0;

        async ValueTask TryAddAsync(string kind, string target, string path)
        {
            if (found.Count >= MaxSymbolsPerRelease || !File.Exists(path))
            {
                return;
            }

            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxSymbolFileBytes || totalBytes > MaxSymbolBundleBytes - info.Length)
            {
                return;
            }

            var cleanTarget = target.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(cleanTarget) || !seen.Add((kind, cleanTarget)))
            {
                return;
            }

            string sha256;
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            }

            totalBytes += info.Length;
            found.Add(new DiscoveredSymbol(kind, cleanTarget, path, sha256, info.Length));
        }

        if (!string.IsNullOrEmpty(wasmSymPath))
        {
            await TryAddAsync("wasm", Path.GetFileName(modulePath), wasmSymPath).ConfigureAwait(false);
        }
        else
        {
            var sidecarSym = $"{modulePath}.sym";
            var sidecarDebug = $"{modulePath}.debug";
            if (File.Exists(sidecarSym))
            {
                await TryAddAsync("wasm", Path.GetFileName(modulePath), sidecarSym).ConfigureAwait(false);
            }
            else if (File.Exists(sidecarDebug))
            {
                await TryAddAsync("wasm", Path.GetFileName(modulePath), sidecarDebug).ConfigureAwait(false);
            }
        }

        var moduleDir = Path.GetDirectoryName(modulePath);
        if (!string.IsNullOrEmpty(moduleDir))
        {
            var guestMap = Path.Combine(moduleDir, "index.js.map");
            await TryAddAsync("guestSourceMap", "index.js", guestMap).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(assetsDirectory))
        {
            string baseDir;
            try
            {
                baseDir = AppProjectLoader.ResolveSafePath(projectDirectory, assetsDirectory);
            }
            catch (ArgumentException)
            {
                return found;
            }

            if (Directory.Exists(baseDir))
            {
                foreach (var fullPath in Directory.EnumerateFiles(baseDir, "*.map", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                }))
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(baseDir, fullPath).Replace('\\', '/');
                    if (rel.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
                    {
                        var target = rel[..^4];
                        await TryAddAsync("browserSourceMap", target, fullPath).ConfigureAwait(false);
                    }
                }
            }
        }

        return found;
    }

    internal static async ValueTask<double> UploadAfterBuildAsync(
        AppsClient apps,
        string projectId,
        PreparedAppUpload prepared,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var ownsWorkDir = false;
        var workDir = prepared.WorkDir;
        if (string.IsNullOrEmpty(workDir))
        {
            workDir = Path.Combine(Path.GetTempPath(), "terrascale-symbols", $"{prepared.AppName}-{Guid.NewGuid():N}");
            ownsWorkDir = true;
        }

        try
        {
            var symPath = prepared.SymbolPath;
            if (symPath is null && ownsWorkDir)
            {
                var stripped = AppWasmSymbols.ExtractAndStrip(prepared.Module.FullPath, workDir);
                symPath = stripped?.SymbolPath;
            }

            var discovered = await DiscoverSymbolsAsync(
                prepared.Project.Directory,
                prepared.OriginalModulePath ?? prepared.Module.FullPath,
                symPath,
                prepared.Project.Manifest.Assets?.Directory,
                ct).ConfigureAwait(false);

            if (discovered.Count == 0)
            {
                return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }

            var digests = discovered.Select(static s => s.Sha256).Distinct(StringComparer.Ordinal).ToArray();
            var missingOutcome = await apps.MissingBlobsAsync(projectId, prepared.AppName, digests, ct).ConfigureAwait(false);
            if (missingOutcome is ApiFailure)
            {
                return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }

            var missing = missingOutcome switch
            {
                MissingBlobsResponse res => res.Missing,
                ApiFailure => [],
            };

            var byDigest = new Dictionary<string, DiscoveredSymbol>(StringComparer.Ordinal);
            foreach (var sym in discovered)
            {
                byDigest.TryAdd(sym.Sha256, sym);
            }

            foreach (var digest in missing)
            {
                if (!byDigest.TryGetValue(digest, out var sym))
                {
                    continue;
                }

                await using var stream = new FileStream(sym.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                var upload = await apps.UploadBlobAsync(
                    projectId,
                    prepared.AppName,
                    digest,
                    stream,
                    decodedBytes: sym.Bytes,
                    compress: true,
                    progress: null,
                    ct).ConfigureAwait(false);
                if (upload is ApiFailure)
                {
                    return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
            }

            var entries = discovered
                .Select(static s => new UploadedReleaseSymbol(s.Kind, s.Target, s.Sha256, s.Bytes))
                .ToArray();
            lock (PendingGate)
            {
                Pending[$"{projectId}/{prepared.AppName}"] = entries;
            }

            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        finally
        {
            if (ownsWorkDir)
            {
                try
                {
                    if (Directory.Exists(workDir))
                    {
                        Directory.Delete(workDir, recursive: true);
                    }
                }
                catch (IOException)
                {
                }
            }
        }
    }

    internal static async ValueTask<bool> AttachPendingAsync(
        Uri endpoint,
        string apiKey,
        string projectId,
        string appName,
        string releaseVersion,
        CancellationToken ct)
    {
        IReadOnlyList<UploadedReleaseSymbol>? entries;
        lock (PendingGate)
        {
            if (!Pending.Remove($"{projectId}/{appName}", out entries) || entries.Count == 0)
            {
                return true;
            }
        }

        if (string.IsNullOrEmpty(apiKey))
        {
            return false;
        }

        var baseUrl = endpoint.ToString().TrimEnd('/');
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var url = $"{baseUrl}/projects/{Uri.EscapeDataString(projectId)}/apps/{Uri.EscapeDataString(appName)}/releases/{Uri.EscapeDataString(releaseVersion)}/symbols";
        var json = JsonSerializer.Serialize(new { symbols = entries });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PutAsync(url, content, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }
}
