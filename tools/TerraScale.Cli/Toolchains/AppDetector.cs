using System.Text.Json;
using System.Text.RegularExpressions;

namespace TerraScale.Cli.Toolchains;

internal sealed record DetectedApp(string Language, string Directory, string? Entry, string BuildCommand, string ComponentPath, IReadOnlyList<string> Evidence);
internal sealed record AmbiguousApp(IReadOnlyList<DetectedApp> Candidates);
internal sealed record UnknownApp(string Message);
internal readonly union AppDetection(DetectedApp, AmbiguousApp, UnknownApp);

internal static class AppDetector
{
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "target", "bin", "obj", "dist", "vendor", ".terrascale", "deps", ".venv", ".build", ".zig-cache", "terrascale_guest"
    };

    internal static ValueTask<AppDetection> DetectAsync(string directory, CancellationToken ct)
    {
        try
        {
            if (Apps.AppStatic.Detect(directory) is { } site)
            {
                return ValueTask.FromResult<AppDetection>(site);
            }
            return ValueTask.FromResult(Scan(new DirectoryInfo(directory), ct));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return ValueTask.FromResult<AppDetection>(new UnknownApp("Check the app folder permissions and TerraScale JSON files, then retry."));
        }
    }

    private static AppDetection Scan(DirectoryInfo root, CancellationToken ct)
    {
        var found = new List<DetectedApp>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        string? missing = null;
        while (pending.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }
            var files = new List<FileInfo>();
            var children = new List<DirectoryInfo>();
            foreach (var item in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                ct.ThrowIfCancellationRequested();
                if (item is DirectoryInfo sub && !Skip.Contains(sub.Name))
                {
                    children.Add(sub);
                }
                else if (item is FileInfo file)
                {
                    files.Add(file);
                }
            }
            var build = Property(files, "terrascale.dev.json", "build");
            var projects = files.Where(f => Project(f.Name) != null).ToList();
            var sources = files.Where(f => Source(f.Extension) != null && Project(f.Name) == null).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
            var hint = build is null ? null : CommandLanguage(build);
            var configured = hint == null ? Property(files, "terrascale.dev.json", "language") : null;
            if (hint == null && configured is "ts" or "go" or "rust" or "csharp" or "python" or "swift" or "kotlin" or "dart" or "blood" or "c" or "cpp" or "zig")
            {
                hint = configured;
            }
            foreach (var child in children)
            {
                pending.Push(child);
            }
            var languages = hint != null ? [hint] : projects.Select(f => Project(f.Name)!).Distinct().ToArray();
            if (languages.Length == 0)
            {
                languages = sources.Select(f => Source(f.Extension)!).Distinct().ToArray();
            }
            if (languages.Length == 0 && build != null)
            {
                missing ??= "custom";
            }
            foreach (var language in languages)
            {
                var project = projects.Find(f => Project(f.Name) == language && f.Name != "tsconfig.json") ?? projects.Find(f => Project(f.Name) == language);
                var source = sources.Find(f => Source(f.Extension) == language && Path.GetFileNameWithoutExtension(f.Name).ToLowerInvariant() is "index" or "main" or "app" or "lib" or "program")
                    ?? sources.Find(f => Source(f.Extension) == language);
                var sourceFolder = children.Find(c => c.Name == "src");
                if (sourceFolder != null && (project != null || build != null) && language is "ts" or "rust" or "blood" or "kotlin")
                {
                    var entries = sourceFolder.EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                        .Where(file => Source(file.Extension) == language).OrderBy(file => file.Name, StringComparer.Ordinal).ToList();
                    source = entries.Find(file => Path.GetFileNameWithoutExtension(file.Name) is "index" or "lib" or "main" or "Main") ?? source ?? entries.FirstOrDefault();
                }
                var evidence = new List<string>();
                if (build != null)
                {
                    evidence.Add("terrascale.dev.json");
                }
                if (project != null)
                {
                    evidence.Add(project.Name);
                }
                var sdk = Marker(language);
                var linked = project != null && Read(project).Contains(sdk, StringComparison.OrdinalIgnoreCase);
                var sourceMarker = language switch { "rust" => "terrascale_app::", "blood" => "terrascale.", _ => sdk };
                if (!linked && !(build?.Contains(sdk, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    var imported = source != null && Read(source).Contains(sourceMarker, StringComparison.OrdinalIgnoreCase) ? source : sources.Find(f => Source(f.Extension) == language && Read(f).Contains(sourceMarker, StringComparison.OrdinalIgnoreCase));
                    if (imported == null && !(language == "swift" && (build?.Contains("guest-swift/", StringComparison.Ordinal) == true ||
                        source != null && Read(source).Contains("func handle(_ request: Request) throws -> Response", StringComparison.Ordinal))))
                    {
                        missing ??= language;
                        continue;
                    }
                    source = imported ?? source;
                }
                if (source != null)
                {
                    evidence.Add(source.Name);
                }
                var entry = source == null ? null : Path.GetRelativePath(dir.FullName, source.FullName).Replace(Path.DirectorySeparatorChar, '/');
                var component = Property(files, "terrascale.app.json", "component") ?? "dist/app.wasm";
                var command = build ?? DefaultBuild(language, entry, project);
                if (command == null)
                {
                    continue;
                }
                found.Add(new(language, dir.FullName, entry, command, component, evidence));
                if (build != null && dir.FullName == root.FullName)
                {
                    return found[^1];
                }
            }
        }
        var candidates = found.Where(app => !found.Any(parent => parent != app &&
            parent.Language == app.Language && app.Evidence.Count == 1 && Source(Path.GetExtension(app.Evidence[0])) != null &&
            app.Directory.StartsWith(parent.Directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))).OrderBy(a => a.Directory, StringComparer.Ordinal).ToArray();
        if (candidates.Length == 1)
        {
            return candidates[0];
        }
        if (candidates.Length > 1)
        {
            return new AmbiguousApp(candidates);
        }
        return new UnknownApp(missing == null
            ? "No app found. Run ts new or choose an app folder."
            : $"This {missing} project needs the TerraScale app SDK. Run ts new to create a starter and add your handlers.");
    }

    private static string Read(FileInfo file)
    {
        using var reader = file.OpenText();
        var buffer = new char[Math.Min(16384, file.Length)];
        return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
    }

    private static string? Property(List<FileInfo> files, string name, string key)
    {
        var file = files.Find(f => f.Name == name);
        if (file == null)
        {
            return null;
        }
        using var input = file.OpenRead();
        using var json = JsonDocument.Parse(input);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
    }

    private static string? Project(string name) => name switch
    {
        "package.json" or "tsconfig.json" => "ts",
        "go.mod" => "go",
        "Cargo.toml" => "rust",
        "pyproject.toml" or "requirements.txt" => "python",
        "Package.swift" => "swift",
        "build.gradle.kts" or "build.gradle" => "kotlin",
        "pubspec.yaml" => "dart",
        "package.blood" => "blood",
        "build.zig" or "build.zig.zon" => "zig",
        _ when name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) => "csharp",
        _ => null
    };

    private static string? Source(string extension) => extension switch
    {
        ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" => "ts",
        ".go" => "go",
        ".rs" => "rust",
        ".cs" => "csharp",
        ".py" => "python",
        ".swift" => "swift",
        ".kt" => "kotlin",
        ".dart" => "dart",
        ".blood" => "blood",
        ".c" => "c",
        ".cpp" or ".cc" or ".cxx" => "cpp",
        ".zig" => "zig",
        _ => null
    };

    private static string? CommandLanguage(string command)
    {
        foreach (var word in command.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var language = word switch
            {
                "go" or "tinygo" => "go",
                "bun" or "ts-app-build" => "ts",
                "cargo" => "rust",
                "dotnet" => "csharp",
                "python3" or "python" => "python",
                "swiftc" => "swift",
                "kotlinc-js" => "kotlin",
                "dart" or "blood" or "zig" => word,
                _ => Source(Path.GetExtension(word))
            };
            if (language != null)
            {
                return language;
            }
        }
        return null;
    }

    private static string Marker(string language) => language switch
    {
        "ts" => "@terrascale/guest",
        "go" => "terrascale/sdk/guest-go",
        "rust" => "terrascale-app",
        "csharp" => "TerraScale.Guest",
        "python" => "terrascale_guest",
        "kotlin" => "import terrascale.",
        "dart" => "terrascale.dart",
        "blood" => "\"terrascale\"",
        "c" or "cpp" => "terrascale.h",
        "zig" => "terrascale.zig",
        _ => "import TerraScale"
    };

    private static string? DefaultBuild(string language, string? entry, FileInfo? project)
    {
        if (entry != null && !Regex.IsMatch(entry, @"\A[a-zA-Z0-9_][a-zA-Z0-9_./-]*\z"))
        {
            return null;
        }
        return language switch
        {
            "go" => "mkdir -p dist && GOOS=wasip1 GOARCH=wasm go build -buildmode=c-shared -ldflags=\"-s -w\" -o dist/app.wasm .",
            "ts" when entry == null => null,
            "ts" => $"bun vendor/terrascale-guest/scripts/ts-app-build.ts --entry {entry} --out dist/app.wasm",
            "rust" => "cargo build --release --target wasm32-wasip1 && mkdir -p dist && cp \"${CARGO_TARGET_DIR:-target}/wasm32-wasip1/release/app.wasm\" dist/app.wasm",
            "csharp" => "dotnet publish -c Release -o dist",
            "python" => "python3 -B -m terrascale_guest",
            "blood" when project != null && Regex.Match(Read(project), "name:\\s*\"([a-zA-Z0-9_-]+)\"") is { Success: true } name => $"bash vendor/guest-blood/build.sh {name.Groups[1].Value}",
            "blood" => null,
            _ when entry != null => $"bash vendor/guest-{(language == "cpp" ? "c" : language)}/build.sh {entry} dist/app.wasm",
            _ => null
        };
    }
}
