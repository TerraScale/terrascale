using System.Collections.Frozen;
using System.Security.Cryptography;
using TerraScale;
using HostingAssetsBinding = TerraScale.Hosting.AppAssetsBinding;
using HostingError = TerraScale.Hosting.HostingError;
using HostingLimits = TerraScale.Hosting.AppPlatformLimits;
using HostingReleaseDigest = TerraScale.Hosting.AppReleaseDigest;

namespace TerraScale.Cli.Apps;

internal sealed record LocalAppAsset(AppAssetEntry Entry, string FullPath);

internal readonly union WalkAssetsResult(IReadOnlyList<LocalAppAsset>, HostingError);

internal static class AppAssetWalker
{
    private static int heldBackWarned;
    private static readonly FrozenDictionary<string, string> MimeTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".cjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".wasm"] = "application/wasm",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".webmanifest"] = "application/manifest+json",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    internal static async ValueTask<WalkAssetsResult> WalkAsync(string projectRoot, HostingAssetsBinding? assets, CancellationToken ct, bool showProgress = true)
    {
        if (assets?.Directory is null)
        {
            return Array.Empty<LocalAppAsset>();
        }

        string baseDir;
        try
        {
            baseDir = AppProjectLoader.ResolveSafePath(projectRoot, assets.Directory);
        }
        catch (ArgumentException ex)
        {
            return HostingError.Invalid($"assets.directory: {ex.Message}");
        }

        if (!Directory.Exists(baseDir))
        {
            return HostingError.Invalid($"assets.directory '{assets.Directory}' does not exist in '{projectRoot}'.");
        }

        var files = new List<LocalAppAsset>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;

        foreach (var fullPath in Directory.EnumerateFiles(baseDir, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
        }))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(baseDir, fullPath).Replace('\\', '/');
            if (rel.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
            {
                if (showProgress && Interlocked.Exchange(ref heldBackWarned, 1) == 0)
                {
                    Console.Error.WriteLine(AppAnsi.Dim("source maps (*.map) are held back from public assets and uploaded privately for symbolication.", error: true));
                }

                continue;
            }

            if (!HostingReleaseDigest.IsValidAssetPath(rel))
            {
                return HostingError.Invalid($"Asset path '{rel}' is invalid. Avoid leading/trailing slashes, '..', ':', '%', '?', '#' or control characters.");
            }

            if (!seen.Add(rel))
            {
                return HostingError.Invalid($"Duplicate asset path '{rel}'.");
            }

            var info = new FileInfo(fullPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            if (files.Count >= HostingLimits.MaxAssets)
            {
                return HostingError.Invalid($"Too many assets in '{assets.Directory}'. The limit is {HostingLimits.MaxAssets} files.");
            }

            if (info.Length > HostingLimits.MaxAssetBundleBytes || totalBytes > HostingLimits.MaxAssetBundleBytes - info.Length)
            {
                return HostingError.Invalid($"Total size of '{assets.Directory}' exceeds {HostingLimits.MaxAssetBundleBytes} bytes.");
            }

            totalBytes += info.Length;
            string sha256;
            await using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            }

            var contentType = GuessContentType(fullPath);
            files.Add(new LocalAppAsset(new AppAssetEntry(rel, sha256, contentType, info.Length), fullPath));
        }

        files.Sort(static (a, b) => string.CompareOrdinal(a.Entry.Path, b.Entry.Path));
        return files;
    }

    internal static string GuessContentType(string path) =>
        MimeTypes.TryGetValue(Path.GetExtension(path), out var mime) ? mime : "application/octet-stream";

    internal static bool IsCompressible(string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("application/xml", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("application/javascript", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("application/wasm", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("application/manifest+json", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase);
}
