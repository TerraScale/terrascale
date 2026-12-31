using System.Security.Cryptography;

namespace TerraScale.Cli.Apps;

internal sealed partial class AppBuildCache
{
    private const int MaxProjectFiles = 20_000;
    private const long MaxProjectBytes = 512L * 1024 * 1024;
    private static readonly HashSet<string> OutputFolders = new(StringComparer.Ordinal)
    {
        ".git", ".terrascale", ".terrascale-data", "dist",
    };
    private static readonly HashSet<string> WorkFolders = new(StringComparer.Ordinal)
    {
        ".blood-build", ".build", ".dart_tool", "__pycache__", "node_modules",
    };
    private static readonly string[] InheritedFiles =
    [
        "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "NuGet.config", "nuget.config",
        ".editorconfig", "Cargo.toml", ".cargo/config.toml", ".cargo/config", "rust-toolchain.toml", "rust-toolchain", "workspace.blood",
    ];
    private static readonly string[] ProjectVariables =
    [
        "BLOOD_", "BUN_", "CARGO_", "CC", "CFLAGS", "CPPFLAGS", "CXX", "DART_", "DOTNET_", "JAVA_", "JDK_", "KOTLIN_", "LDFLAGS", "MSBUILD",
        "NETWASM_", "NODE_", "NUGET_", "PUB_", "PYTHON", "RUST", "SWIFT", "TS_APP_", "TS_DEV", "WASI_", "WASM_", "ZIG",
    ];

    internal static bool IsTemplateCommand(string command) => command is GoCommand or TsCommand || AppNewCommand.IsTemplateBuild(command);

    private static async Task<string?> ProjectKeyAsync(string directory, string command, IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string> tools, IncrementalHash hash, Action<string> add, CancellationToken ct)
    {
        for (var parent = Directory.GetParent(directory); parent is not null; parent = parent.Parent)
        {
            if (InheritedFiles.Any(name => File.Exists(Path.Combine(parent.FullName, name))))
            {
                return null;
            }
        }
        foreach (var tool in tools)
        {
            add(tool);
        }
        var probe = $"for tool in {Compilers(command)}; do file=$(command -v \"$tool\") || continue; readlink -f \"$file\" || printf '%s\\n' \"$file\"; \"$tool\" --version 2>/dev/null || \"$tool\" version || exit 1; done";
        var versions = await AppBuildRunner.RunAsync(directory, probe, false, ct, env);
        if (versions.ExitCode != 0 || tools.Count == 0 && string.IsNullOrWhiteSpace(versions.Output))
        {
            return null;
        }
        add(versions.Output);
        foreach (var pair in env.Where(static pair => ProjectVariables.Any(prefix => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            add(pair.Key);
            add(pair.Value);
        }

        var files = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(directory)]);
        long bytes = 0;
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            var top = folder.FullName == directory;
            var entries = folder.GetFileSystemInfos();
            var dotnet = entries.Any(static entry => entry.Name.EndsWith(".csproj", StringComparison.Ordinal));
            var rust = entries.Any(static entry => entry.Name == "Cargo.toml");
            foreach (var item in entries)
            {
                if (item is DirectoryInfo && (WorkFolders.Contains(item.Name) || top && OutputFolders.Contains(item.Name)
                    || dotnet && item.Name is "bin" or "obj" || rust && item.Name == "target"))
                {
                    continue;
                }
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return null;
                }
                if (item is DirectoryInfo child)
                {
                    pending.Push(child);
                    continue;
                }
                files.Add(item.FullName);
                bytes += ((FileInfo)item).Length;
                if (files.Count > MaxProjectFiles || bytes > MaxProjectBytes)
                {
                    return null;
                }
            }
        }
        if (command.StartsWith("cargo ", StringComparison.Ordinal) && !files.Contains(Path.Combine(directory, "Cargo.lock")))
        {
            return null;
        }
        foreach (var path in files)
        {
            if (Path.GetFileName(path) is "Cargo.toml" or "pubspec.yaml" || path.EndsWith(".csproj", StringComparison.Ordinal)
                || path.EndsWith(".props", StringComparison.Ordinal) || path.EndsWith(".targets", StringComparison.Ordinal))
            {
                if (LeavesProject(directory, path, await File.ReadAllTextAsync(path, ct)))
                {
                    return null;
                }
            }
            add(Path.GetRelativePath(directory, path));
            await using var file = File.OpenRead(path);
            hash.AppendData(await SHA256.HashDataAsync(file, ct));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Compilers(string command) => command switch
    {
        _ when command.StartsWith("dotnet ", StringComparison.Ordinal) => "dotnet bun",
        _ when command.StartsWith("cargo ", StringComparison.Ordinal) => "rustc cargo cc",
        _ when command.StartsWith("python3 ", StringComparison.Ordinal) => "python3",
        _ when command.Contains("/guest-blood/", StringComparison.Ordinal) => "blood bun clang wasm-ld wasm2wat",
        _ when command.Contains("/guest-dart/", StringComparison.Ordinal) => "dart bun",
        _ when command.Contains("/guest-kotlin/", StringComparison.Ordinal) => "bun javac",
        _ when command.Contains("/guest-swift/", StringComparison.Ordinal) => "swiftc wasm-ld",
        _ => "zig",
    };

    private static bool LeavesProject(string directory, string path, string text)
    {
        var depth = Path.GetRelativePath(directory, Path.GetDirectoryName(path)!) is var relative && relative == "."
            ? 0 : relative.Split(Path.DirectorySeparatorChar).Length;
        var normalized = text.Replace('\\', '/');
        var climb = string.Concat(Enumerable.Repeat("../", depth + 1));
        return normalized.Contains(climb, StringComparison.Ordinal);
    }
}
