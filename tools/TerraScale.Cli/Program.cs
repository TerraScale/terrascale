using System.Globalization;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class Program
{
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
        ts branch COMMAND             Create a schema-only branch database and compare schemas
        ts domain COMMAND             Register, verify and manage app domains and paths
        ts container COMMAND          Inspect usage and request a container release
        ts sdk update [folder]        Update TerraScale/ to the app SDK bundled with this ts
        ts info [folder]              Show the ts version, app SDK, preview and remote settings
        ts --version                  Print the ts version

        Use --port PORT or --no-watch with dev. Set TS_API_URL, TS_PROJECT_ID and
        TS_API_KEY for remote commands. Use --name APP to override terrascale.json.
        Use --version SHA with rollback or --expected-version SHA with deploy or
        rollback. Add --read-only to limit database access to reads. Specify
        --database and --queues for each release. Remote commands support --json for scripts.
        Builds are reused while sources, .NET SDK and ts are unchanged. Add
        --rebuild to build or deploy to force a fresh build.
        Run ts migrate --help for database migration sources, options and examples.
        Run ts schema help for versioned schema templates and rollouts.
        Run ts branch help for schema-only branch databases.
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["help", "domain" or "container"])
        {
            return ManagementCommand.Help(args[1]);
        }
        if (args.Length == 2 && args[0] == "help" && args[1] == "migrate")
        {
            return MigrateCommand.WriteHelp();
        }
        if (args.Length == 2 && args[0] == "help" && args[1] == "schema")
        {
            return await SchemaCommand.RunAsync(["schema", "help"], CancellationToken.None);
        }
        if (args.Length == 2 && args[0] == "help" && args[1] == "branch")
        {
            return await BranchCommand.RunAsync(["branch", "help"], CancellationToken.None);
        }
        if (args is ["--version"] or ["version"])
        {
            Console.WriteLine(CliInfo.Version);
            return 0;
        }
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            Console.WriteLine(Help);
            return 0;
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
            return Error(error.Message);
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var command = args[0];
        if (command is "domain" or "container")
        {
            return await ManagementCommand.RunAsync(args, ct);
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
        if (command == "info")
        {
            return await InfoCommand.RunAsync(args, ct);
        }
        if (command == "sdk")
        {
            return args is ["sdk", "update"] or ["sdk", "update", _]
                ? await Scaffold.UpdateSdkAsync(args.Length == 3 ? args[2] : ".", ct)
                : Error("Run ts sdk update [folder].");
        }
        if (command == "new")
        {
            return args.Length == 2
                ? await Scaffold.CreateAsync(args[1], new DirectoryInfo(args[1]).Name, ct)
                : Error("Run ts new my-app.");
        }
        if (command is not ("dev" or "build" or "deploy" or "list" or "status" or "rollback" or "delete" or "invoke"))
        {
            return Error("Unknown command. Run ts help.");
        }

        string? target = null;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i];
            if (!flag.StartsWith('-') && target is null && command != "list")
            {
                target = flag;
                continue;
            }

            var toggle = (flag == "--json" && command is not ("dev" or "build"))
                || (flag == "--yes" && command == "delete")
                || (flag is "--read-only" or "--create-only" or "--preview" && command == "deploy")
                || (flag == "--rebuild" && command is "build" or "deploy")
                || (flag == "--no-watch" && command == "dev");
            var valued = (flag == "--port" && command == "dev")
                || (flag == "--name" && command is "deploy" or "dev" or "build" or "invoke")
                || (flag is "--wasm" or "--database" or "--queues" && command == "deploy")
                || (flag == "--version" && command == "rollback")
                || (flag == "--expected-version" && command is "deploy" or "rollback" or "invoke");
            if (!toggle && (!valued || i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                || !options.TryAdd(flag, toggle ? "" : args[++i]))
            {
                return Error($"Check argument '{flag}'. Run ts help.");
            }
        }

        if (command == "delete" && (target is null || !options.ContainsKey("--yes")))
        {
            return Error("Deleting an app permanently removes its releases, accounts and data. Run ts delete APP --yes.");
        }

        var project = command is "dev" or "build" or "deploy";
        var directory = Path.GetFullPath(project ? target ?? "." : ".");
        var name = command == "list" ? "" : (project || command == "invoke" ? options.GetValueOrDefault("--name") : target)
            ?? await ReadNameAsync(directory, ct);
        if (command != "list" && !AppOrigins.IsValidName(name))
        {
            return Error("Choose an app name with 1–32 lowercase letters, digits or hyphens in terrascale.json or on the command line.");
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
            return Error("Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_API_KEY for remote commands.");
        }

        var version = options.GetValueOrDefault("--version");
        var expected = options.GetValueOrDefault("--expected-version");
        if (version is not null && !AppOrigins.IsValidVersion(version)
            || expected is not null && !AppOrigins.IsValidVersion(expected))
        {
            return Error("Use a full 64-character lowercase SHA-256 version from ts status.");
        }
        var json = options.ContainsKey("--json");
        if (command == "invoke")
        {
            if (target is null || !target.StartsWith("/api/", StringComparison.Ordinal))
            {
                return Error("Use ts invoke /api/PATH --name APP and supply the function body on stdin.");
            }
            var buffer = new char[HostingLimits.MaxRequestBytes + 1];
            var length = Console.IsInputRedirected ? await Console.In.ReadBlockAsync(buffer.AsMemory(), ct) : 0;
            if (System.Text.Encoding.UTF8.GetByteCount(buffer.AsSpan(0, length)) > HostingLimits.MaxRequestBytes)
            {
                return Error("The function body is too large.");
            }
            return await RemoteApps.InvokeAsync(endpoint, projectId, name, token, target, new string(buffer, 0, length), expected, json, ct);
        }
        var database = options.GetValueOrDefault("--database");
        var readOnly = options.ContainsKey("--read-only");
        var createOnly = options.ContainsKey("--create-only");
        if (createOnly && expected is not null)
        {
            return Error("Choose either --create-only or --expected-version.");
        }
        if ((readOnly && database is null) || (database is not null && !AppPersonalDatabase.IsSelector(database) && !Engine.Identifiers.IsValidName(database)))
        {
            return Error("Use --database NAME with an optional --read-only.");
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
                return Error("Choose either --preview, --wasm or --rebuild.");
            }
            return await PreviewAsync(directory, ct) switch
            {
                byte[] bytes => await RemoteAsync(bytes),
                HostingError error => Error(error.Message),
            };
        }
        if (file is not null)
        {
            return await AppBuild.ReadAsync(file, ct) switch
            {
                byte[] bytes => await RemoteAsync(bytes),
                HostingError error => Error(error.Message),
            };
        }

        await WarnSdkAsync(directory, ct);
        return await AppBuild.PublishAsync(directory, rebuild, sharedCompiler: false, ct) switch
        {
            AppBuildOutput { Stamp: null } => Error(ChangedDuringBuild),
            AppBuildOutput { Cached: true, Stamp: { } stamp } output => await ReusedAsync(output.Component, stamp),
            AppBuildOutput output => await RemoteAsync(output.Component),
            HostingError error => Error(error.Message),
        };

        async Task<int> ReusedAsync(byte[] component, BuildStamp stamp)
        {
            Console.Error.WriteLine($"Sources unchanged since the build at {stamp.BuiltAt:u}. Deploying it. Add --rebuild to build again.");
            return await RemoteAsync(component);
        }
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
        var stamp = stamped.Stamp;
        if (stamp.Sdk != CliInfo.Sdk)
        {
            return HostingError.Invalid("The app SDK changed since the preview. Run ts dev again.");
        }
        if (stamp.Cli != CliInfo.Version)
        {
            return HostingError.Invalid($"The preview was built by ts {stamp.Cli}, but this is ts {CliInfo.Version}. Run ts dev again.");
        }

        var sdk = await CliInfo.CheckSdkAsync(directory, ct);
        if (!sdk.Current)
        {
            return HostingError.Invalid($"TerraScale/ does not match the app SDK bundled with ts {CliInfo.Version}: {sdk.Describe()}. Run ts sdk update, then ts dev.");
        }

        if (await AppSources.FingerprintAsync(directory, ct) != stamp.Sources)
        {
            return HostingError.Invalid("Sources changed since the last ts dev build. Wait for ts dev to finish rebuilding or run ts deploy.");
        }

        Console.Error.WriteLine($"Deploying the ts dev build {stamp.Component[..12]} from {stamp.BuiltAt:u}.");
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

    internal static bool TryReadRemote(out Uri endpoint, out string projectId, out string token, bool owner = false)
    {
        projectId = Environment.GetEnvironmentVariable("TS_PROJECT_ID") ?? "";
        token = Environment.GetEnvironmentVariable(owner ? "TS_OWNER_TOKEN" : "TS_API_KEY") ?? "";
        if (!Uri.TryCreate(Environment.GetEnvironmentVariable("TS_API_URL"), UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttps && !(parsed.IsLoopback && parsed.Scheme == Uri.UriSchemeHttp))
            || parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0
            || string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(token))
        {
            endpoint = new Uri("https://localhost/");
            return false;
        }

        endpoint = parsed;
        return true;
    }

    internal static async Task<string> ReadNameAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, "terrascale.json");
        if (!File.Exists(path))
        {
            return new DirectoryInfo(directory).Name;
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

    internal static int Error(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
