using System.Diagnostics;
using System.Reflection;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal static partial class AppNewCommand
{
    private const string NotesSetup = "Public notes. Local development creates the database and notes collection on loopback. Deploy asks before creating missing databases or collections. For CI use --create-databases.";
    private const string ResourcePrefix = "Templates.apps.";
    private const string GuestSdkPrefix = "GuestSdk.";

    private sealed record TemplateSpec(
        string Id,
        string Language,
        string SdkTargetDir,
        string Summary,
        string BuildCommand,
        string RuntimeNote);

    internal static bool IsTemplateBuild(string command) => Templates.Any(template => template.BuildCommand == command);

    private static readonly TemplateSpec[] Templates =
    [
        new("go-web", "go", "deps/terrascale-guest", "Waitlist & feedback roadmap (Go Wasm, HTML, light/dark CSS)",
            "mkdir -p dist && GOOS=wasip1 GOARCH=wasm go build -buildmode=c-shared -ldflags=\"-s -w\" -o dist/app.wasm .",
            "Uses vendored github.com/TerraScale/terrascale/sdk/guest-go. Run ts dev locally or build smaller binaries with tinygo build -target=wasip1 -buildmode=c-shared -no-debug -o dist/app.wasm ."),
        new("go-live", "go", "deps/terrascale-guest", "Live team pulse board using the ABI v2 live directive and rooms",
            "mkdir -p dist && GOOS=wasip1 GOARCH=wasm go build -buildmode=c-shared -ldflags=\"-s -w\" -o dist/app.wasm .",
            "Uses vendored github.com/TerraScale/terrascale/sdk/guest-go. Open two tabs under ts dev to watch /live stream updates from the pulse room."),
        new("ts-web", "ts", "vendor/terrascale-guest", "Searchable team link shelf (TypeScript, Bun, light/dark CSS)",
            "bun vendor/terrascale-guest/scripts/ts-app-build.ts --entry src/index.ts --out dist/app.wasm",
            "Uses vendored @terrascale/guest (sdk/guest-ts). URLs are restricted to http:// and https:// with auto-escaped html templates."),
        new("ts-ai", "ts", "vendor/terrascale-guest", "Private AI chat workspace using host secretHeaders",
            "bun vendor/terrascale-guest/scripts/ts-app-build.ts --entry src/index.ts --out dist/app.wasm",
            "Uses vendored @terrascale/guest (sdk/guest-ts). Set the AI_API_KEY secret before sending prompts: ts secrets set AI_API_KEY --stdin"),
        new("rust-api", "rust", "vendor/terrascale-app", "JSON CRUD API for /api/items (Rust wasm32-wasip1)",
            "cargo build --release --target wasm32-wasip1 && mkdir -p dist && cp target/wasm32-wasip1/release/app.wasm dist/app.wasm",
            "Uses vendored terrascale-app (sdk/guest-rust) with instances: \"long-lived\". Routes: GET /health, CRUD /api/items."),
        new("csharp-web", "csharp", "vendor", "C# notes (Preview).",
            "dotnet publish app.csproj -c Release -o dist",
            NotesSetup),
        new("blood-web", "blood", "vendor", "Blood notes (Preview).",
            "bash vendor/guest-blood/build.sh notes",
            NotesSetup),
        new("python-web", "python", ".", "Python notes (Preview). New instances start slowly.",
            "python3 -B -m terrascale_guest",
            NotesSetup),
        new("swift-web", "swift", "vendor/guest-swift", "Swift notes (Preview). Slow builds on Linux x64.",
            "bash vendor/guest-swift/build.sh App.swift dist/app.wasm",
            NotesSetup),
        new("c-web", "c", "vendor/guest-c", "C notes (Preview). Linux x64 toolchain.",
            "bash vendor/guest-c/build.sh app.c dist/app.wasm",
            NotesSetup),
        new("cpp-web", "c", "vendor/guest-c", "C++20 notes (Preview). Linux x64 toolchain.",
            "bash vendor/guest-c/build.sh app.cpp dist/app.wasm",
            NotesSetup),
        new("zig-web", "zig", "vendor/guest-zig", "Zig notes (Preview). Linux x64 toolchain.",
            "bash vendor/guest-zig/build.sh app.zig dist/app.wasm",
            NotesSetup),
        new("kotlin-web", "kotlin", "vendor", "Kotlin notes (Preview). No timers. Use scheduled jobs.",
            "bash vendor/guest-kotlin/build.sh Main.kt dist/app.wasm",
            NotesSetup),
        new("dart-web", "dart", "vendor", "Dart notes (Preview). No timers. Use scheduled jobs.",
            "bash vendor/guest-dart/build.sh main.dart dist/app.wasm",
            NotesSetup),
    ];

    internal static int WriteNewHelp()
    {
        Console.WriteLine("""
            ts new <name> [--template ID] [--dir FOLDER] [--json]

            Create a new TerraScale ABI v2 app from an embedded starter template
            with the matching guest SDK included. Without
            --template, prompts interactively in a terminal or prints the list
            when not a TTY.

            """);
        PrintTemplateList(Console.Out);
        return AppExitCodes.Ok;
    }

    internal static async Task<int> RunNewAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (args.Any(static a => a is "--help" or "-h"))
        {
            return json
                ? AppCliOutput.WriteJson(new { templates = Templates.Select(t => new { template = t.Id, language = t.Id == "cpp-web" ? "cpp" : t.Language, summary = t.Summary }) })
                : WriteNewHelp();
        }

        string? name = null;
        string? templateArg = null;
        string? dirArg = null;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--json")
            {
                continue;
            }
            if (!token.StartsWith('-') && name is null)
            {
                name = token;
                continue;
            }

            Program.SplitOption(token, out var flag, out var inlineValue);
            if (flag is "--template" or "-t")
            {
                if (!TryReadOptionValue(args, ref i, flag, inlineValue, out var value, out var error))
                {
                    return AppCliOutput.WriteError(error, json, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                templateArg = value;
                continue;
            }

            if (flag == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, flag, inlineValue, out var value, out var error))
                {
                    return AppCliOutput.WriteError(error, json, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                dirArg = value;
                continue;
            }

            return AppCliOutput.WriteError($"Unknown argument '{token}'. Run ts new --help.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (name is null)
        {
            return AppCliOutput.WriteError("Run ts new <name> --template <id>. Run ts new --help for templates.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (!AppOrigins.IsValidName(name))
        {
            return AppCliOutput.WriteError("Use 1-32 lowercase letters, digits or hyphens for <name>. Start with a letter and end with a letter or digit.", json, "invalid_name", exitCode: AppExitCodes.Usage);
        }

        var selected = ResolveTemplate(templateArg, json);
        if (selected is null)
        {
            return json
                ? AppCliOutput.WriteError("Choose a valid --template. Run ts new --help.", json, "invalid_template", exitCode: AppExitCodes.Usage)
                : AppExitCodes.Usage;
        }

        var targetDir = Path.GetFullPath(dirArg ?? name);
        var dbName = name.Replace('-', '_');
        var files = ReadEmbeddedTemplate(selected.Id);
        if (files.Count == 0)
        {
            return AppCliOutput.WriteError($"Embedded template '{selected.Id}' is missing from this ts build. Reinstall TerraScale.Cli.", json, "template_missing", exitCode: AppExitCodes.Error);
        }

        var sdkFiles = ReadEmbeddedGuestSdk(selected.Language);
        if (sdkFiles.Count == 0)
        {
            return AppCliOutput.WriteError($"Embedded guest SDK '{selected.Language}' is missing from this ts build. Reinstall TerraScale.Cli.", json, "sdk_missing", exitCode: AppExitCodes.Error);
        }

        var planned = new List<(string RelativePath, string Content, bool ReplaceTokens)>(files.Count + sdkFiles.Count);
        foreach (var file in files)
        {
            planned.Add((file.RelativePath, file.Content, true));
        }

        foreach (var file in sdkFiles)
        {
            planned.Add(($"{selected.SdkTargetDir}/{file.RelativePath}", file.Content, false));
        }

        var existing = planned
            .Select(file => Path.Combine(targetDir, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)))
            .Where(File.Exists)
            .ToArray();
        if (existing.Length > 0)
        {
            var list = string.Join(", ", existing.Take(5));
            return AppCliOutput.WriteError($"Refusing to overwrite existing files: {list}", json, "file_exists", exitCode: AppExitCodes.Conflict);
        }

        var created = new Stack<string>();
        try
        {
            Directory.CreateDirectory(targetDir);
            foreach (var file in planned)
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(targetDir, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                var rendered = file.ReplaceTokens
                    ? file.Content
                        .Replace("{{APP_NAME}}", name, StringComparison.Ordinal)
                        .Replace("{{APP_DB_NAME}}", dbName, StringComparison.Ordinal)
                    : file.Content;

                await using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                created.Push(destination);
                var bytes = Encoding.UTF8.GetBytes(rendered);
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            foreach (var path in created)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not remove '{path}': {cleanup.Message}");
                }
            }

            ct.ThrowIfCancellationRequested();
            return AppCliOutput.WriteError($"Could not create '{name}': {ex.Message}", json, "io_error", exitCode: AppExitCodes.Error);
        }

        if (json)
        {
            return AppCliOutput.WriteJson(new
            {
                folder = targetDir,
                template = selected.Id,
                language = selected.Id == "cpp-web" ? "cpp" : selected.Language,
                next = "ts dev",
            });
        }

        Console.WriteLine($"Created {AppAnsi.Bold(name)} ({selected.Id}) in {targetDir}");
        Console.WriteLine($"Files ({files.Count} starter, {sdkFiles.Count} vendored SDK in {selected.SdkTargetDir}/):");
        foreach (var file in files.OrderBy(static f => f.RelativePath, StringComparer.Ordinal))
        {
            Console.WriteLine($"  {file.RelativePath}");
        }

        Console.WriteLine();
        Console.WriteLine("Next steps:");
        Console.WriteLine($"  1. cd {dirArg ?? name}");
        Console.WriteLine("  2. ts dev");
        Console.WriteLine("  3. ts deploy");
        Console.WriteLine("The first build downloads the compiler if you do not have it.");
        Console.WriteLine();
        Console.WriteLine(selected.RuntimeNote);
        return AppExitCodes.Ok;
    }

    private static TemplateSpec? ResolveTemplate(string? templateArg, bool json)
    {
        if (!string.IsNullOrWhiteSpace(templateArg))
        {
            var match = Templates.FirstOrDefault(t => string.Equals(t.Id, templateArg.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }

            if (json)
            {
                return null;
            }
            Console.Error.WriteLine($"Unknown template '{templateArg}'.");
            PrintTemplateList(Console.Error);
            return null;
        }

        if (json)
        {
            return null;
        }

        if (!Program.Interactive(json))
        {
            Console.Error.WriteLine("Missing --template in a non-interactive terminal.");
            PrintTemplateList(Console.Error);
            return null;
        }

        Console.WriteLine("Choose a template:");
        for (var i = 0; i < Templates.Length; i++)
        {
            Console.WriteLine($"  {i + 1}) {Templates[i].Id,-10} {Templates[i].Summary}");
        }

        Console.Write($"Enter number or template id [1-{Templates.Length}]: ");
        var answer = Console.In.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(answer))
        {
            Console.Error.WriteLine("No template selected.");
            return null;
        }

        if (int.TryParse(answer, out var index) && index >= 1 && index <= Templates.Length)
        {
            return Templates[index - 1];
        }

        var byName = Templates.FirstOrDefault(t => string.Equals(t.Id, answer, StringComparison.OrdinalIgnoreCase));
        if (byName is not null)
        {
            return byName;
        }

        Console.Error.WriteLine($"Invalid selection '{answer}'.");
        PrintTemplateList(Console.Error);
        return null;
    }

    private static void PrintTemplateList(TextWriter writer)
    {
        writer.WriteLine("Available templates:");
        foreach (var template in Templates)
        {
            writer.WriteLine($"  {template.Id,-10} {template.Summary}");
        }
    }


    private static bool IsOnPath(string binary)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar))
        {
            return false;
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                if (File.Exists(Path.Combine(dir, binary + ext)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasRustWasmTarget()
    {
        try
        {
            var psi = new ProcessStartInfo("rustc", ["--print", "target-libdir", "--target", "wasm32-wasip1"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(5000);
            return process.ExitCode == 0 && output.Length > 0 && Directory.Exists(output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static List<(string RelativePath, string Content)> ReadEmbeddedTemplate(string templateId) =>
        ReadEmbeddedPrefix(ResourcePrefix + templateId);

    private static List<(string RelativePath, string Content)> ReadEmbeddedGuestSdk(string language) =>
        language switch
        {
            "dart" or "kotlin" => ReadJavaScriptGuest(language),
            "blood" or "csharp" => ReadGuestWithSpec(language),
            _ => ReadEmbeddedPrefix(GuestSdkPrefix + language),
        };

    private static List<(string RelativePath, string Content)> ReadGuestWithSpec(string language)
    {
        var sdk = ReadEmbeddedPrefix(GuestSdkPrefix + language);
        var spec = ReadEmbeddedPrefix(GuestSdkPrefix + "spec")
            .Where(file => language == "blood"
                ? file.RelativePath == "exports.json"
                : file.RelativePath.StartsWith("generated/cs/", StringComparison.Ordinal))
            .ToList();
        if (sdk.Count == 0 || spec.Count == 0)
        {
            return [];
        }
        return [
            .. sdk.Select(file => ($"guest-{language}/{file.RelativePath}", file.Content)),
            .. spec.Select(file => ($"guest-spec/{file.RelativePath}", file.Content)),
        ];
    }

    private static List<(string RelativePath, string Content)> ReadJavaScriptGuest(string language)
    {
        var files = ReadEmbeddedPrefix(GuestSdkPrefix + language)
            .Select(file => ($"guest-{language}/{file.RelativePath}", file.Content)).ToList();
        if (language == "kotlin")
        {
            files.AddRange(ReadEmbeddedPrefix(GuestSdkPrefix + "dart")
                .Where(file => file.RelativePath.StartsWith("scripts/", StringComparison.Ordinal))
                .Select(file => ($"guest-dart/{file.RelativePath}", file.Content)));
        }
        files.AddRange(ReadEmbeddedPrefix(GuestSdkPrefix + "ts")
            .Where(file => file.RelativePath is "scripts/toolchain.ts" or "scripts/engine.gz.b64" or "scripts/THIRD-PARTY-NOTICES")
            .Select(file => ($"guest-ts/{file.RelativePath}", file.Content)));
        return files;
    }

    private static List<(string RelativePath, string Content)> ReadEmbeddedPrefix(string prefix)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var results = new List<(string RelativePath, string Content)>();

        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var tail = resourceName[prefix.Length..].Replace('\\', '/');
            if (!tail.StartsWith('/'))
            {
                continue;
            }

            var relativePath = tail[1..];
            if (relativePath.Length == 0)
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                continue;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            results.Add((relativePath, reader.ReadToEnd()));
        }

        return results;
    }

    private static bool TryReadOptionValue(
        string[] args,
        ref int index,
        string flag,
        string? inlineValue,
        out string value,
        out string error)
    {
        if (inlineValue is not null)
        {
            if (inlineValue.Length == 0)
            {
                value = "";
                error = $"Option '{flag}' requires a value.";
                return false;
            }

            value = inlineValue;
            error = "";
            return true;
        }

        if (index + 1 >= args.Length || args[index + 1].StartsWith('-'))
        {
            value = "";
            error = $"Option '{flag}' requires a value.";
            return false;
        }

        value = args[++index];
        error = "";
        return true;
    }
}
