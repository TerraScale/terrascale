using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal sealed partial class AppBuildCache(string directory, string command, IReadOnlyDictionary<string, string> environment, IReadOnlyList<string> tools, string key, string root)
{
    private const long Limit = 256L * 1024 * 1024;
    private const string TsCommand = "bun vendor/terrascale-guest/scripts/ts-app-build.ts --entry src/index.ts --out dist/app.wasm";
    private const string GoCommand = "mkdir -p dist && GOOS=wasip1 GOARCH=wasm go build -buildmode=c-shared -ldflags=\"-s -w\" -o dist/app.wasm .";
    private const string GoFlags = "-buildvcs=false -trimpath";
    private static readonly string[] BuildVariables = ["GO", "CGO_", "BUN_", "NODE_", "NPM_CONFIG_", "TSC_", "TS_APP_", "TS_DEV"];
    private readonly string module = Path.Combine(directory, "dist", "app.wasm");
    private readonly string entry = Path.Combine(root, key + ".bin");

    internal static async Task<AppBuildCache?> OpenAsync(string directory, string? component, string command,
        IReadOnlyDictionary<string, string> environment, IReadOnlyList<string> tools, CancellationToken ct)
    {
        if (!IsTemplateCommand(command) || component != "dist/app.wasm" || OperatingSystem.IsWindows())
        {
            return null;
        }
        var digest = await KeyAsync(directory, command, environment, tools, ct);
        return digest is null ? null : new(directory, command, environment, tools, digest, Root());
    }

    private static string Root()
    {
        var cache = Environment.GetEnvironmentVariable("TS_CACHE_DIR");
        if (string.IsNullOrWhiteSpace(cache))
        {
            var parent = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            if (string.IsNullOrWhiteSpace(parent))
            {
                parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsMacOS() ? "Library/Caches" : ".cache");
            }
            cache = Path.Combine(parent, "terrascale");
        }
        return Path.Combine(cache, "build");
    }

    internal static async Task<FileStream> LockAsync(string directory, bool showProgress, CancellationToken ct)
    {
        var folder = Path.Combine(Root(), "locks");
        Directory.CreateDirectory(folder);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory))));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(Path.Combine(folder, name + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 6000)
            {
                if (attempt == 10 && showProgress)
                {
                    Console.Error.WriteLine("Waiting for another build of this folder.");
                }
                await Task.Delay(100, ct);
            }
        }
    }

    internal static void Prepare(string command, Dictionary<string, string> environment)
    {
        environment.Remove("ACTIONS_ID_TOKEN_REQUEST_TOKEN");
        environment.Remove("ACTIONS_ID_TOKEN_REQUEST_URL");
        if (command == GoCommand && string.IsNullOrEmpty(environment.GetValueOrDefault("GOFLAGS")))
        {
            environment["GOFLAGS"] = GoFlags;
        }
    }

    private static bool AffectsBuild(string name) =>
        BuildVariables.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static async Task<string?> KeyAsync(string directory, string command, IReadOnlyDictionary<string, string> env, IReadOnlyList<string> tools, CancellationToken ct)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
            }
            Add(typeof(AppBuildCache).Assembly.ManifestModule.ModuleVersionId.ToString());
            Add(typeof(AppBuildCache).Assembly.GetName().Version!.ToString());
            Add(directory);
            Add(command);

            foreach (var pair in env.Where(pair => AffectsBuild(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                Add(pair.Key);
                Add(pair.Value);
            }
            if (command == TsCommand)
            {
                return await TypeScriptKeyAsync(directory, env, hash, Add, ct);
            }
            if (command != GoCommand)
            {
                return await ProjectKeyAsync(directory, command, env, tools, hash, Add, ct);
            }
            var settings = await AppBuildRunner.RunAsync(directory,
                "GOOS=wasip1 GOARCH=wasm go env -json", false, ct, env);
            if (settings.ExitCode != 0)
            {
                return null;
            }
            using var go = JsonDocument.Parse(settings.Output);
            string? Setting(string name) => go.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
            if (Setting("GOFLAGS") is not (null or "" or GoFlags) || Setting("GOWORK") is not (null or "" or "off")
                || Setting("CGO_ENABLED") != "0" || Setting("GOMOD") != Path.Combine(directory, "go.mod"))
            {
                return null;
            }
            var list = await AppBuildRunner.RunAsync(directory,
                "GOOS=wasip1 GOARCH=wasm go list -deps -buildmode=c-shared -json=Dir,GoFiles,SFiles,HFiles,SysoFiles,EmbedFiles,Module,Standard .",
                false, ct, env);
            if (list.ExitCode != 0)
            {
                return null;
            }
            foreach (var setting in go.RootElement.EnumerateObject())
            {
                if (setting.Name != "GOGCCFLAGS")
                {
                    Add(setting.Name);
                    Add(setting.Value.GetRawText());
                }
            }
            var files = new SortedSet<string>(StringComparer.Ordinal) { Path.Combine(directory, "go.mod") };
            if (File.Exists(Path.Combine(directory, "go.sum")))
            {
                files.Add(Path.Combine(directory, "go.sum"));
            }
            using var json = new MemoryStream(Encoding.UTF8.GetBytes(list.Output));
            await foreach (var package in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(json, topLevelValues: true, cancellationToken: ct))
            {
                if (package.TryGetProperty("Standard", out var standard) && standard.GetBoolean())
                {
                    continue;
                }
                Add(package.GetRawText());
                var path = package.GetProperty("Dir").GetString()!;
                if (package.TryGetProperty("Module", out var mod) && mod.TryGetProperty("GoMod", out var goMod))
                {
                    files.Add(goMod.GetString()!);
                }
                foreach (var field in new[] { "GoFiles", "SFiles", "HFiles", "SysoFiles", "EmbedFiles" })
                {
                    if (!package.TryGetProperty(field, out var names))
                    {
                        continue;
                    }
                    if (field == "SFiles" && names.GetArrayLength() != 0)
                    {
                        return null;
                    }
                    foreach (var file in names.EnumerateArray())
                    {
                        files.Add(Path.Combine(path, file.GetString()!));
                    }
                }
            }
            foreach (var path in files)
            {
                Add(path);
                await using var file = File.OpenRead(path);
                hash.AppendData(await SHA256.HashDataAsync(file, ct));
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static async Task<string?> TypeScriptKeyAsync(string directory, IReadOnlyDictionary<string, string> env,
        IncrementalHash hash, Action<string> add, CancellationToken ct)
    {
        const string inspect = """
            bun -e '
            const compiler = new Bun.Transpiler({loader:"ts"});
            const config = await Bun.file("tsconfig.json").json();
            const paths = config.compilerOptions?.paths;
            if (config.extends || config.references || config.compilerOptions?.baseUrl ||
                JSON.stringify(paths?.["@terrascale/guest"]) !== JSON.stringify(["./vendor/terrascale-guest/src/index.ts"])) process.exit(1);
            for (const file of new Bun.Glob("src/**/*").scanSync({dot:true,onlyFiles:true})) {
                if (!file.endsWith(".ts")) process.exit(1);
                const text = await Bun.file(file).text();
                if (/\b(?:import|require)\s*\(|<reference/.test(text)) process.exit(1);
                for (const item of compiler.scan(text).imports) {
                    if (item.path === "@terrascale/guest") continue;
                    if (!item.path.startsWith("./") || item.path.includes("..") || item.path.includes("\\")) process.exit(1);
                }
            }
            console.log(Bun.version, Bun.revision);' && if command -v tsc >/dev/null; then tsc --version; fi
            """;
        var files = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Stack<DirectoryInfo>();
        foreach (var name in new[] { "src", "vendor", "public" })
        {
            var folder = new DirectoryInfo(Path.Combine(directory, name));
            if (folder.Exists)
            {
                pending.Push(folder);
            }
        }
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                if (item is DirectoryInfo child)
                {
                    pending.Push(child);
                }
                else
                {
                    files.Add(item.FullName);
                }
            }
        }
        foreach (var name in new[] { "package.json", "tsconfig.json", "bun.lock", "bun.lockb", "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "bunfig.toml" })
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                files.Add(path);
            }
        }
        if (!files.Contains(Path.Combine(directory, "src", "index.ts")) || !files.Contains(Path.Combine(directory, "package.json"))
            || !files.Contains(Path.Combine(directory, "vendor", "terrascale-guest", "scripts", "ts-app-build.ts"))
            || files.Any(file => (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0))
        {
            return null;
        }
        var tools = await AppBuildRunner.RunAsync(directory, inspect, false, ct, env);
        if (tools.ExitCode != 0 || string.IsNullOrWhiteSpace(tools.Output))
        {
            return null;
        }
        add(tools.Output);
        foreach (var path in files)
        {
            add(path);
            await using var file = File.OpenRead(path);
            hash.AppendData(await SHA256.HashDataAsync(file, ct));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal async Task<bool> RestoreAsync(CancellationToken ct)
    {
        try
        {
            if (new FileInfo(entry) is not { Exists: true, Length: > 64 and <= AppPlatformLimits.MaxModuleBytes + 64 })
            {
                return false;
            }
            var data = await File.ReadAllBytesAsync(entry, ct);
            if (data.Length < 72 || !data.AsSpan(0, 32).SequenceEqual(Convert.FromHexString(key))
                || !data.AsSpan(32, 32).SequenceEqual(SHA256.HashData(data.AsSpan(64)))
                || !AppReleaseDigest.HasCoreWasmMagic(data.AsSpan(64, 8)))
            {
                return false;
            }
            await WriteAsync(module, data.AsMemory(64), ct);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            if (await AppBuildRunner.ValidateModuleAsync(module, ct) is not AppModuleArtifact artifact
                || await KeyAsync(directory, command, environment, tools, ct) != key)
            {
                return;
            }
            var data = new byte[artifact.Bytes + 64];
            Convert.FromHexString(key).CopyTo(data, 0);
            Convert.FromHexString(artifact.Sha256).CopyTo(data, 32);
            await using var file = File.OpenRead(module);
            await file.ReadExactlyAsync(data.AsMemory(64), ct);
            await WriteAsync(entry, data, ct);
            long bytes = 0;
            foreach (var item in new DirectoryInfo(root).EnumerateFiles("*.bin").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                bytes += item.Length;
                if (bytes > Limit)
                {
                    item.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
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
}
