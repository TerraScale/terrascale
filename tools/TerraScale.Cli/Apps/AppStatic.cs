using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TerraScale.Cli.Toolchains;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal static partial class AppStatic
{
    private const int PayloadLimit = 8 * 1024 * 1024;
    private static readonly string[] Outputs = ["dist", "build", "out", "public"];
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "thumbs.db", "desktop.ini", "__MACOSX", "id_rsa", "id_dsa", "id_ed25519", "id_ecdsa",
        "package.json", "package-lock.json", "yarn.lock", "bun.lock", "bun.lockb", "pnpm-lock.yaml",
        "terrascale.dev.json", "terrascale.app.json", "credentials.json", "secrets.json", "service-account.json"
    };

    internal static DetectedApp? Detect(string directory)
    {
        var root = Path.GetFullPath(directory);
        bool Exists(string file) => File.Exists(Path.Combine(root, file));
        if (!Directory.Exists(root) || Exists(AppProjectLoader.ManifestFileName))
        {
            return null;
        }
        var command = "";
        if (Exists("package.json"))
        {
            using var package = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "package.json")));
            if (package.RootElement is { ValueKind: JsonValueKind.Object } json &&
                json.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object &&
                scripts.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(build.GetString()))
            {
                var manager = Exists("pnpm-lock.yaml") ? "pnpm" : Exists("yarn.lock") ? "yarn" : Exists("package-lock.json") ? "npm" : "bun";
                command = manager + " run build";
            }
        }
        var entry = Output(root, command.Length > 0);
        return entry is null && command.Length == 0 ? null :
            new DetectedApp("static", root, entry, command, ".terrascale/site.wasm", [command.Length > 0 ? "package.json" : "index.html"]);
    }

    private static string? Output(string root, bool built)
    {
        foreach (var folder in built ? Outputs : Outputs.Prepend(""))
        {
            var path = Path.Combine(root, folder);
            if (File.Exists(Path.Combine(path, "index.html")) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                return path;
            }
        }
        return null;
    }

    internal static string? SavedName(string directory)
    {
        var link = Path.Combine(directory, ".terrascale", "project.json");
        var name = File.Exists(link) && JsonNode.Parse(File.ReadAllText(link)) is JsonObject obj ? obj["appName"]?.ToString() : null;
        return AppOrigins.IsValidName(name) ? name : null;
    }

    internal static LoadAppProjectResult Project(DetectedApp site, string? nameOverride)
    {
        var slug = Regex.Replace(new DirectoryInfo(site.Directory).Name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0 || !char.IsAsciiLetter(slug[0]) || AppOrigins.IsReservedName(slug))
        {
            slug = "site-" + slug;
        }
        var name = nameOverride ?? SavedName(site.Directory) ?? slug[..Math.Min(32, slug.Length)].TrimEnd('-');
        var raw = JsonSerializer.SerializeToElement(new { abi = AppPlatformLimits.Abi, name, assets = new { path = "/ts-files" } }, Program.CompactJson);
        return AppManifestReader.Read(raw, new AppPlanLimits(int.MaxValue, 4096, TimeSpan.FromMinutes(5), 1024, AppPlanLimits.DefaultUploadBytes)) switch
        {
            HostingError error => error,
            AppManifest manifest => new LoadedAppProject(site.Directory, "", raw, manifest, site.ComponentPath, AppDevConfig.Empty),
        };
    }

    internal static async ValueTask<AppDeployBuildResult> BuildAsync(DetectedApp site, AppDeployRequest options, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var loaded = Project(site, options.AppNameOverride);
        if (loaded is HostingError invalid)
        {
            return new AppDeployFailure(invalid.Message, invalid.Code, AppExitCodes.Usage);
        }
        var project = loaded switch
        {
            LoadedAppProject value => value,
            HostingError => throw new InvalidOperationException(),
        };
        if (!options.NoBuild && site.BuildCommand.Length > 0)
        {
            var manager = site.BuildCommand.Split(' ')[0];
            var tools = await ToolchainManager.EnsureAsync(manager == "bun" ? "ts" : manager, true, null, ct);
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .Where(e => !((string)e.Key).StartsWith("TS_", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(e => (string)e.Key, e => (string)e.Value!, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (tools is ToolchainEnvironment environment)
            {
                foreach (var pair in environment.Variables)
                {
                    env[pair.Key] = pair.Value;
                }
                env["PATH"] = string.Join(Path.PathSeparator, environment.PathEntries.Append(env.GetValueOrDefault("PATH") ?? ""));
            }
            else if (tools is ToolchainFailure failure && manager == "bun")
            {
                return new AppDeployFailure(failure.Message, failure.Code, AppExitCodes.Error);
            }
            var result = await AppBuildRunner.RunAsync(site.Directory, site.BuildCommand, options.StreamBuildOutput, ct, env);
            if (result.ExitCode != 0)
            {
                return new AppDeployFailure($"Check that {manager} is installed and run {site.BuildCommand} in the site folder.", "build_failed", AppExitCodes.Error, BuildFailed: true);
            }
        }
        var root = Output(site.Directory, site.BuildCommand.Length > 0);
        if (root is null || (site.BuildCommand.Length > 0 && Directory.Exists(Path.Combine(site.Directory, ".next"))
            && Path.GetFileName(root) != "out"))
        {
            return new AppDeployFailure("No static index.html found. Export to dist, build, out or public. Server-rendered apps need a server.", "static_export_required", AppExitCodes.Usage);
        }
        var assets = new List<LocalAppAsset>();
        var skipped = 0;
        byte[]? home = null;
        byte[]? missing = null;
        long size = 0;
        var dirs = new Stack<DirectoryInfo>();
        dirs.Push(new DirectoryInfo(root));
        while (dirs.TryPop(out var dir))
        {
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (Skip(item))
                {
                    skipped++;
                    continue;
                }
                if (item is DirectoryInfo child)
                {
                    dirs.Push(child);
                    continue;
                }
                var file = (FileInfo)item;
                var path = Path.GetRelativePath(root, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (!AppReleaseDigest.IsValidAssetPath(path) || assets.Count >= AppPlatformLimits.MaxAssets ||
                    file.Length > AppPlatformLimits.MaxAssetBundleBytes - size)
                {
                    return new AppDeployFailure("Check file names and reduce the number or size of site files.", "invalid_assets", AppExitCodes.Usage);
                }
                var bytes = await File.ReadAllBytesAsync(file.FullName, ct);
                if (bytes.AsSpan().IndexOf("PRIVATE KEY-----"u8) >= 0 || bytes.AsSpan().IndexOf("PuTTY-User-Key-File-"u8) >= 0)
                {
                    skipped++;
                    continue;
                }
                if (path == "index.html")
                {
                    home = bytes;
                }
                else if (path == "404.html")
                {
                    missing = bytes;
                }
                size += bytes.Length;
                var entry = new TerraScale.AppAssetEntry(path, Convert.ToHexStringLower(SHA256.HashData(bytes)), AppAssetWalker.GuessContentType(path), bytes.Length);
                assets.Add(new LocalAppAsset(entry, file.FullName));
            }
        }
        assets.Sort((a, b) => string.CompareOrdinal(a.Entry.Path, b.Entry.Path));
        if (skipped > 0)
        {
            Console.Error.WriteLine($"warning: excluded {skipped} private, hidden, linked or development files and folders.");
        }
        if (options.ShowProgress)
        {
            Console.Error.WriteLine($"site  {assets.Count} files  {AppCliOutput.FormatBytes(size)}");
        }
        if (home is null)
        {
            return new AppDeployFailure("Use a regular public index.html file.", "missing_index", AppExitCodes.Usage);
        }
        using var payload = new MemoryStream();
        using var writer = new BinaryWriter(payload, Encoding.UTF8, true);
        void Field(byte[] bytes)
        {
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        Field(home);
        Field(missing ?? []);
        foreach (var asset in assets)
        {
            Field(Encoding.UTF8.GetBytes("/" + asset.Entry.Path));
            Field(Encoding.UTF8.GetBytes("/ts-files/" + string.Join('/', asset.Entry.Path.Split('/').Select(Uri.EscapeDataString))));
        }
        writer.Write(0);
        if (payload.Length > PayloadLimit)
        {
            return new AppDeployFailure("Reduce index.html, 404.html and file names to 8 MiB combined.", "site_too_large", AppExitCodes.Usage);
        }
        var folder = Path.Combine(site.Directory, ".terrascale");
        if (Directory.CreateDirectory(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return new AppDeployFailure("Use a regular .terrascale folder.", "invalid_folder", AppExitCodes.Usage);
        }
        var modulePath = Path.Combine(site.Directory, site.ComponentPath);
        await SaveAsync(modulePath, Module(payload.ToArray()), ct);
        if (!options.Development && options.Endpoint is not null)
        {
            var link = Path.Combine(folder, "project.json");
            var data = File.Exists(link) ? JsonNode.Parse(await File.ReadAllTextAsync(link, ct)) as JsonObject : new JsonObject
            {
                ["projectId"] = Environment.GetEnvironmentVariable("TS_PROJECT_ID"),
                ["endpoint"] = options.Endpoint.AbsoluteUri,
            };
            if (data is not null && data["appName"]?.ToString() != project.Manifest.Name)
            {
                data["appName"] = project.Manifest.Name;
                await SaveAsync(link, JsonSerializer.SerializeToUtf8Bytes(data, Program.CompactJson), ct);
            }
        }
        return await AppBuildRunner.ValidateModuleAsync(modulePath, ct) switch
        {
            HostingError error => new AppDeployFailure(error.Message, error.Code, AppExitCodes.Usage),
            AppModuleArtifact module => new AppDeployBuild(project, module, site.BuildCommand, false, Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, assets),
        };
    }

    private static bool Skip(FileSystemInfo item) =>
        item.Name.StartsWith('.') || item.Name.EndsWith('~') || item.Name.StartsWith("~$", StringComparison.Ordinal) || Excluded.Contains(item.Name)
        || (item.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0
        || item.Extension.ToLowerInvariant() is ".pem" or ".key" or ".pfx" or ".p12" or ".jks" or ".keystore" or ".ppk" or ".map" or ".swp" or ".swo" or ".bak" or ".tmp" or ".kdbx" or ".gpg" or ".asc" or ".env" or ".sublime-workspace" or ".code-workspace";

    private static async Task SaveAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            File.Move(temporary, path, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static byte[] Module(byte[] payload)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write7BitEncodedInt(Segments + 1);
        writer.Write(Convert.FromBase64String(ModuleData));
        writer.Write(new byte[] { 0, 0x41, 0x80, 0x08, 0x0b });
        writer.Write7BitEncodedInt(payload.Length);
        writer.Write(payload);
        using var wasm = new MemoryStream();
        using var output = new BinaryWriter(wasm);
        output.Write(Convert.FromBase64String(ModulePrefix));
        output.Write((byte)11);
        output.Write7BitEncodedInt((int)data.Length);
        data.WriteTo(wasm);
        return wasm.ToArray();
    }
}
