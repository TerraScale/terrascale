using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class Program
{
    internal static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        MaxDepth = 64,
    };

    private const string Help = """
        TerraScale · C# apps and functions

        ts new my-app                 Create a live starter app with the bundled app SDK
        ts dev [folder]               Run locally with persistent data and hot reload
        ts build [folder]             Compile to bin/<name>.wasm
        ts deploy [folder]            Build, validate and activate a release
        ts deploy --preview           Publish the exact ts dev build if sources still match
        ts deploy --wasm FILE         Activate a prebuilt component
        ts deploy --create-only       Require a new app name
        ts deploy --database NAME     Bind a project database or @personal for signed-in users
        ts deploy --queues A,B        Run the app as a worker for queues in that database
        ts invoke /api/PATH           Call an admin function with a body from stdin
        ts list                       List apps for the current project
        ts status [app]               Show the active URL and release history
        ts rollback [app]             Switch back to the previous release
        ts delete APP --yes           Delete the app, releases, accounts and state
        ts migrate SOURCE PATH        Import Firebase JSON, Supabase CSV or a Turso export
        ts schema COMMAND             Generate, publish, preview and apply schema templates
        ts schema types [FILE]        Generate TypeScript types from a schema
        ts branch COMMAND             Create a schema-only branch database and compare schemas
        ts functions COMMAND          Init, run, deploy, tail logs and manage secrets for JS functions
        ts domain COMMAND             Register, verify and manage app domains and paths
        ts container COMMAND          Inspect usage and request a container release
        ts registry COMMAND           Push an OCI image to the project registry and list tags
        ts transfer COMMAND           Offer a project to another account, or accept one
        ts sdk update [folder]        Update TerraScale/ to the app SDK bundled with this ts
        ts info [folder]              Show the ts version, app SDK, preview and remote settings
        ts --version                  Print the ts version

        Use --port PORT or --no-watch with dev. Set TS_API_URL, TS_PROJECT_ID and
        TS_API_KEY (or TS_OWNER_TOKEN for domain, container and registry commands).
        Use --name APP to override terrascale.json. Use --version SHA with rollback
        or --expected-version SHA with deploy or rollback. Add --read-only to limit
        database access to reads. Specify --database and --queues for each release.
        Remote commands support --json for scripts. Builds are reused while sources,
        .NET SDK and ts are unchanged. Add --rebuild to build or deploy to force a
        fresh build. Run ts <command> --help for command options and examples.
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--version"] or ["-v"] or ["-V"] or ["version"])
        {
            Console.WriteLine(CliInfo.Version);
            return 0;
        }
        if (args.Length == 0 || args is ["help"] or ["--help"] or ["-h"])
        {
            Console.WriteLine(Help);
            return 0;
        }
        if (args.Length == 2 && args[0] == "help")
        {
            return await WriteHelpTopicAsync(args[1]);
        }
        if (args[0] == "help")
        {
            return Error($"Unknown help topic '{string.Join(' ', args.Skip(1))}'. Run ts help.", args.Contains("--json", StringComparer.Ordinal), "invalid_arguments");
        }

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        try
        {
            return await RunAsync(args, shutdown.Token);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return Error(error.Message, args.Contains("--json", StringComparer.Ordinal), "invalid_request");
        }
    }

    private static async Task<int> WriteHelpTopicAsync(string topic) => topic switch
    {
        "domain" or "container" => ManagementCommand.Help(topic),
        "registry" => RegistryCommand.Help(),
        "transfer" => TransferCommand.Help(),
        "migrate" => MigrateCommand.WriteHelp(),
        "schema" => await SchemaCommand.RunAsync(["schema", "help"], CancellationToken.None),
        "branch" => await BranchCommand.RunAsync(["branch", "help"], CancellationToken.None),
        "functions" => FunctionsCommand.Help(),
        "info" => InfoCommand.WriteHelp(),
        "new" or "dev" or "build" or "deploy" or "list" or "status" or "rollback" or "delete" or "invoke" or "sdk" => WriteCommandHelp(topic),
        _ => Error($"Unknown help topic '{topic}'. Run ts help."),
    };

    private static int WriteCommandHelp(string command)
    {
        Console.WriteLine(command switch
        {
            "new" => "ts new FOLDER [--name APP]\n\nCreate a live starter app with the bundled app SDK.",
            "dev" => "ts dev [folder] [--name APP] [--port PORT] [--no-watch]\n\nRun locally with persistent data and hot reload.",
            "build" => "ts build [folder] [--name APP] [--rebuild]\n\nCompile to bin/<name>.wasm.",
            "deploy" => "ts deploy [folder] [--name APP] [--preview | --wasm FILE] [--rebuild] [--create-only] [--expected-version SHA] [--database NAME [--read-only]] [--json]\n\nBuild, validate and activate a release.",
            "list" => "ts list [--json]\n\nList apps for the current project.",
            "status" => "ts status [app] [--name APP] [--json]\n\nShow the active URL and release history.",
            "rollback" => "ts rollback [app] [--name APP] [--version SHA] [--expected-version SHA] [--json]\n\nSwitch back to a previous release.",
            "delete" => "ts delete APP --yes [--json]\n\nDelete the app, releases, accounts and state.",
            "invoke" => "ts invoke /api/PATH [--name APP] [--expected-version SHA] [--json]\n\nCall an admin function with a body from stdin.",
            "sdk" => "ts sdk update [folder]\n\nUpdate TerraScale/ to the app SDK bundled with this ts.",
            _ => Help,
        });
        return 0;
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var command = args[0];
        if (command is "domain" or "container")
        {
            return await ManagementCommand.RunAsync(args, ct);
        }
        if (command == "transfer")
        {
            return await TransferCommand.RunAsync(args, ct);
        }
        if (command == "registry")
        {
            return await RegistryCommand.RunAsync(args, ct);
        }
        if (command == "migrate")
        {
            return await MigrateCommand.RunAsync(args, ct);
        }
        if (command == "schema")
        {
            return await SchemaCommand.RunAsync(args, ct);
        }
        if (command == "branch")
        {
            return await BranchCommand.RunAsync(args, ct);
        }
        if (command == "functions")
        {
            return await FunctionsCommand.RunAsync(args, ct);
        }
        if (command == "info")
        {
            return await InfoCommand.RunAsync(args, ct);
        }
        if (command == "sdk")
        {
            if (args.Skip(1).Any(static arg => arg is "--help" or "-h" or "help"))
            {
                return WriteCommandHelp("sdk");
            }
            return args is ["sdk", "update"] or ["sdk", "update", _]
                ? await Scaffold.UpdateSdkAsync(args.Length == 3 ? args[2] : ".", ct)
                : Error("Run ts sdk update [folder].");
        }
        if (command == "new")
        {
            return await RunNewAsync(args, ct);
        }
        if (command is not ("dev" or "build" or "deploy" or "list" or "status" or "rollback" or "delete" or "invoke"))
        {
            return Error("Unknown command. Run ts help.", args.Contains("--json", StringComparer.Ordinal), "unknown_command");
        }

        string? target = null;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return WriteCommandHelp(command);
            }

            if (!arg.StartsWith('-') && target is null && command != "list")
            {
                target = arg;
                continue;
            }

            SplitOption(arg, out var flag, out var inlineValue);
            var toggle = (flag == "--json" && command is not ("dev" or "build"))
                || (flag == "--yes" && command == "delete")
                || (flag is "--read-only" or "--create-only" or "--preview" && command == "deploy")
                || (flag == "--rebuild" && command is "build" or "deploy")
                || (flag == "--no-watch" && command == "dev");
            var valued = (flag == "--port" && command == "dev")
                || (flag == "--name" && command is "deploy" or "dev" or "build" or "invoke" or "status" or "rollback" or "delete")
                || (flag is "--wasm" or "--database" or "--queues" && command == "deploy")
                || (flag == "--version" && command == "rollback")
                || (flag == "--expected-version" && command is "deploy" or "rollback" or "invoke");
            if (toggle)
            {
                if (inlineValue is not null || !options.TryAdd(flag, ""))
                {
                    return Error($"Check argument '{arg}'. Run ts {command} --help.", args.Contains("--json", StringComparer.Ordinal));
                }
                continue;
            }

            if (!valued)
            {
                return Error($"Check argument '{arg}'. Run ts {command} --help.", args.Contains("--json", StringComparer.Ordinal));
            }

            string value;
            if (inlineValue is not null)
            {
                if (inlineValue.Length == 0)
                {
                    return Error($"Option '{flag}' requires a value. Run ts {command} --help.", args.Contains("--json", StringComparer.Ordinal));
                }
                value = inlineValue;
            }
            else
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                {
                    return Error($"Option '{flag}' requires a value. Run ts {command} --help.", args.Contains("--json", StringComparer.Ordinal));
                }
                value = args[++i];
            }

            if (!options.TryAdd(flag, value))
            {
                return Error($"Use '{flag}' once. Run ts {command} --help.", args.Contains("--json", StringComparer.Ordinal));
            }
        }

        var json = options.ContainsKey("--json");
        if (command == "delete")
        {
            var deleteName = target ?? options.GetValueOrDefault("--name");
            if (deleteName is null || !options.ContainsKey("--yes"))
            {
                return Error("Deleting an app permanently removes its releases, accounts and data. Run ts delete APP --yes.", json);
            }
            target = deleteName;
        }

        var project = command is "dev" or "build" or "deploy";
        var directory = Path.GetFullPath(project ? target ?? "." : ".");
        string? resolvedName;
        if (command == "list")
        {
            resolvedName = "";
        }
        else if (project || command == "invoke")
        {
            resolvedName = options.GetValueOrDefault("--name")
                ?? await ReadNameAsync(directory, allowDirectoryFallback: project, ct);
        }
        else
        {
            resolvedName = target ?? options.GetValueOrDefault("--name")
                ?? await ReadNameAsync(directory, allowDirectoryFallback: false, ct);
        }

        if (command != "list" && resolvedName is null)
        {
            return Error($"No terrascale.json found in '{directory}'. Pass an app name or --name APP.", json);
        }

        var name = resolvedName ?? "";
        if (command != "list" && !AppOrigins.IsValidName(name))
        {
            return Error("Choose an app name with 1–32 lowercase letters, digits or hyphens in terrascale.json or on the command line.", json);
        }

        if (command == "dev")
        {
            if (!int.TryParse(options.GetValueOrDefault("--port", "5080"), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                || port is < 1 or > 65535)
            {
                return Error("Use --port followed by a port between 1 and 65535.");
            }
            return await DevServer.RunAsync(directory, name, port, !options.ContainsKey("--no-watch"), ct);
        }

        var rebuild = options.ContainsKey("--rebuild");
        if (command == "build")
        {
            await WarnSdkAsync(directory, ct);
            return await AppBuild.PublishAsync(directory, rebuild, sharedCompiler: false, ct) switch
            {
                AppBuildOutput { Stamp: null } => Error(ChangedDuringBuild),
                AppBuildOutput output => await SaveAsync(directory, name, output, ct),
                HostingError error => Error(error.Message),
            };
        }

        if (!TryReadRemote(out var endpoint, out var projectId, out var token))
        {
            return Error("Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_API_KEY for remote commands.", json, "configuration");
        }

        var version = options.GetValueOrDefault("--version");
        var expected = options.GetValueOrDefault("--expected-version");
        if (version is not null && !AppOrigins.IsValidVersion(version)
            || expected is not null && !AppOrigins.IsValidVersion(expected))
        {
            return Error("Use a full 64-character lowercase SHA-256 version from ts status.", json);
        }
        if (command == "invoke")
        {
            if (target is null || !target.StartsWith("/api/", StringComparison.Ordinal))
            {
                return Error("Use ts invoke /api/PATH --name APP and supply the function body on stdin.", json);
            }
            var buffer = new char[HostingLimits.MaxRequestBytes + 1];
            var length = Console.IsInputRedirected ? await Console.In.ReadBlockAsync(buffer.AsMemory(), ct) : 0;
            if (System.Text.Encoding.UTF8.GetByteCount(buffer.AsSpan(0, length)) > HostingLimits.MaxRequestBytes)
            {
                return Error("The function body is too large.", json);
            }
            return await RemoteApps.InvokeAsync(endpoint, projectId, name, token, target, new string(buffer, 0, length), expected, json, ct);
        }
        var database = options.GetValueOrDefault("--database");
        var readOnly = options.ContainsKey("--read-only");
        var createOnly = options.ContainsKey("--create-only");
        if (createOnly && expected is not null)
        {
            return Error("Choose either --create-only or --expected-version.", json);
        }
        if ((readOnly && database is null) || (database is not null && !AppPersonalDatabase.IsSelector(database) && !Engine.Identifiers.IsValidName(database)))
        {
            return Error("Use --database NAME with an optional --read-only.", json);
        }
        IReadOnlyList<string>? queues = options.GetValueOrDefault("--queues")?.Split(',', StringSplitOptions.TrimEntries);
        if (queues is not null && (database is null || AppPersonalDatabase.IsSelector(database) || readOnly || !AppQueues.IsList(AppQueues.Normalize(queues)!)))
        {
            return Error($"Use --queues with a writable project database, listing 1 to {HostingLimits.MaxQueues} distinct queue names.");
        }
        Task<int> RemoteAsync(byte[]? component) =>
            RemoteApps.RunAsync(command, endpoint, projectId, name, token, component, version, expected, database, readOnly, createOnly, queues, json, ct);
        if (command != "deploy")
        {
            return await RemoteAsync(null);
        }
        var file = options.GetValueOrDefault("--wasm");
        if (options.ContainsKey("--preview"))
        {
            if (file != null || rebuild)
            {
                return Error("Choose either --preview, --wasm or --rebuild.", json);
            }
            return await PreviewAsync(directory, ct) switch
            {
                byte[] bytes => await RemoteAsync(bytes),
                HostingError error => Error(error.Message, json),
            };
        }
        if (file is not null)
        {
            if (rebuild)
            {
                return Error("Choose either --wasm or --rebuild.", json);
            }
            if (target is not null)
            {
                return Error("Do not pass a project folder alongside --wasm.", json);
            }
            return await AppBuild.ReadAsync(file, ct) switch
            {
                byte[] bytes => await RemoteAsync(bytes),
                HostingError error => Error(error.Message, json),
            };
        }

        await WarnSdkAsync(directory, ct);
        return await AppBuild.PublishAsync(directory, rebuild, sharedCompiler: false, ct) switch
        {
            AppBuildOutput { Stamp: null } => Error(ChangedDuringBuild, json),
            AppBuildOutput { Cached: true, Stamp: { } stamp } output => await ReusedAsync(output.Component, stamp),
            AppBuildOutput output => await RemoteAsync(output.Component),
            HostingError error => Error(error.Message, json),
        };

        async Task<int> ReusedAsync(byte[] component, BuildStamp stamp)
        {
            Console.Error.WriteLine($"Sources unchanged since the build at {stamp.BuiltAt:u}. Deploying it. Add --rebuild to build again.");
            return await RemoteAsync(component);
        }
    }

    private static async Task<int> RunNewAsync(string[] args, CancellationToken ct)
    {
        string? folder = null;
        string? explicitName = null;
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token is "--help" or "-h")
            {
                return WriteCommandHelp("new");
            }
            if (!token.StartsWith('-') && folder is null)
            {
                folder = token;
                continue;
            }
            SplitOption(token, out var flag, out var inlineValue);
            if (flag == "--name" && explicitName is null)
            {
                if (inlineValue is not null)
                {
                    if (inlineValue.Length == 0)
                    {
                        return Error("Option '--name' requires a value. Run ts new --help.");
                    }
                    explicitName = inlineValue;
                    continue;
                }
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    explicitName = args[++i];
                    continue;
                }
            }
            return Error($"Check argument '{token}'. Run ts new --help.");
        }

        if (folder is null)
        {
            return Error("Run ts new my-app.");
        }

        var name = explicitName ?? new DirectoryInfo(Path.GetFullPath(folder)).Name;
        return await Scaffold.CreateAsync(folder, name, ct);
    }

    private const string ChangedDuringBuild = "Files changed during the build. Run the command again once your edits are saved.";

    private static async Task<AppBytesResult> PreviewAsync(string directory, CancellationToken ct)
    {
        return await BuildStore.ReadAsync(BuildStore.PreviewDirectory(directory), ct) switch
        {
            StampedComponent stamped => await CheckPreviewAsync(directory, stamped, ct),
            MissingStamp => HostingError.Invalid("No preview found. Run ts dev first or use ts deploy to build from source."),
            HostingError error => HostingError.Invalid($"The preview is not usable. {error.Message} Run ts dev again."),
        };
    }

    private static async Task<AppBytesResult> CheckPreviewAsync(string directory, StampedComponent stamped, CancellationToken ct)
    {
        var check = await BuildStore.VerifyPreviewAsync(directory, stamped.Stamp, sdkStatus: null, ct);
        if (!check.Ready)
        {
            return HostingError.Invalid(check.Message);
        }

        Console.Error.WriteLine($"Deploying the ts dev build {stamped.Stamp.Component[..12]} from {stamped.Stamp.BuiltAt:u}.");
        return stamped.Component;
    }

    internal static async Task WarnSdkAsync(string directory, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(directory, "TerraScale")))
        {
            return;
        }

        var sdk = await CliInfo.CheckSdkAsync(directory, ct);
        if (!sdk.Current)
        {
            Console.Error.WriteLine($"TerraScale/ differs from the app SDK bundled with ts {CliInfo.Version}: {sdk.Describe()}. Run ts sdk update to update it.");
        }
    }

    internal static void SplitOption(string token, out string flag, out string? value)
    {
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            var eq = token.IndexOf('=');
            if (eq > 2)
            {
                flag = token[..eq];
                value = token[(eq + 1)..];
                return;
            }
        }

        flag = token;
        value = null;
    }

    internal static string? ReadEnv(params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    internal static bool HasControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryReadRemote(out Uri endpoint, out string projectId, out string token, bool owner = false)
    {
        var rawUrl = ReadEnv("TS_API_URL", "TS_URL", "TERRASCALE_URL");
        projectId = ReadEnv("TS_PROJECT_ID", "TERRASCALE_PROJECT_ID") ?? "";
        token = owner
            ? (ReadEnv("TS_OWNER_TOKEN", "TERRASCALE_TOKEN") ?? "")
            : (ReadEnv("TS_API_KEY", "TS_KEY", "TERRASCALE_API_KEY") ?? "");
        if (rawUrl is null
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttps && !(parsed.IsLoopback && parsed.Scheme == Uri.UriSchemeHttp))
            || parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0
            || string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(token)
            || HasControlChars(projectId) || HasControlChars(token))
        {
            endpoint = new Uri("https://localhost/");
            return false;
        }

        endpoint = parsed;
        return true;
    }

    internal static async Task<string?> ReadNameAsync(string directory, bool allowDirectoryFallback, CancellationToken ct)
    {
        var path = Path.Combine(directory, "terrascale.json");
        if (!File.Exists(path))
        {
            return allowDirectoryFallback ? new DirectoryInfo(directory).Name : null;
        }

        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return document.RootElement is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()! : "";
    }

    private static async Task<int> SaveAsync(string directory, string name, AppBuildOutput output, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetFullPath(directory), "bin", name + ".wasm");
        await AppBuild.SaveAsync(file, output.Component, ct);
        if (output.Cached)
        {
            Console.Error.WriteLine("Sources unchanged. Reused the previous build. Add --rebuild to build again.");
        }
        Console.WriteLine($"{file}  {output.Component.Length} bytes  {AppBundles.Digest(output.Component)}");
        return 0;
    }

    internal static int Error(string message, bool json = false, string code = "error", string? requestId = null, int exitCode = 1)
    {
        if (json)
        {
            Console.Error.WriteLine(SerializeErrorJson(message, code, requestId));
        }
        else
        {
            var suffix = !string.IsNullOrWhiteSpace(requestId) ? $" (request {requestId})" : "";
            Console.Error.WriteLine($"{message}{suffix}");
        }

        return exitCode;
    }

    internal static string SerializeErrorJson(string message, string code = "error", string? requestId = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("error", message);
            writer.WriteString("code", string.IsNullOrWhiteSpace(code) ? "error" : code);
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                writer.WriteString("requestId", requestId);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
