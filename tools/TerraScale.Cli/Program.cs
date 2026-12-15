using System.Globalization;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class Program
{
    private const string Help = """
        TerraScale · C# apps and functions

        ts new my-app                 Create a live starter app
        ts dev [folder]               Run locally with persistent data and hot reload
        ts build [folder]             Compile to bin/<name>.wasm
        ts deploy [folder]            Build, validate and activate a release
        ts deploy --preview           Publish the last successful ts dev build
        ts deploy --wasm FILE         Activate a prebuilt component
        ts deploy --create-only       Require a new app name
        ts deploy --database NAME     Grant this release access to a project database
        ts deploy --queues A,B        Run the app as a worker for queues in that database
        ts invoke /api/PATH           Call an admin function with a body from stdin
        ts list                       List apps for the current project
        ts status [app]               Show the active URL and release history
        ts rollback [app]             Switch back to the previous release
        ts delete APP --yes           Delete the app, releases, accounts and state
        ts migrate SOURCE PATH        Import Firebase JSON, Supabase CSV or Turso SQLite
        ts schema COMMAND             Generate, publish, preview and apply schema templates
        ts branch COMMAND             Create a schema-only branch database and compare schemas

        Use --port PORT or --no-watch with dev. Set TS_API_URL, TS_PROJECT_ID and
        TS_API_KEY for remote commands. Use --name APP to override terrascale.json.
        Use --version SHA with rollback or --expected-version SHA with deploy or
        rollback. Add --read-only to limit database access to reads. Specify
        --database and --queues for each release. Remote commands support --json for scripts.
        Run ts migrate --help for database migration sources, options and examples.
        Run ts schema help for versioned schema templates and rollouts.
        Run ts branch help for schema-only branch databases.
        """;

    public static async Task<int> Main(string[] args)
    {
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

        if (command == "build")
        {
            return await AppBuild.PublishAsync(directory, ct) switch
            {
                byte[] bytes => await SaveAsync(directory, name, bytes, ct),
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
        if ((readOnly && database is null) || (database is not null && !Engine.Identifiers.IsValidName(database)))
        {
            return Error("Use --database NAME with an optional --read-only.");
        }
        IReadOnlyList<string>? queues = options.GetValueOrDefault("--queues")?.Split(',', StringSplitOptions.TrimEntries);
        if (queues is not null && (database is null || readOnly || !AppQueues.IsList(AppQueues.Normalize(queues)!)))
        {
            return Error($"Use --queues with --database and without --read-only, listing 1 to {HostingLimits.MaxQueues} distinct queue names.");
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
            if (file != null)
            {
                return Error("Choose either --preview or --wasm.");
            }
            file = AppBuild.PreviewPath(directory);
            if (!File.Exists(file))
            {
                return Error("No preview found. Run ts dev first or use ts deploy to build from source.");
            }
        }
        var built = file is null ? await AppBuild.PublishAsync(directory, ct) : await AppBuild.ReadAsync(file, ct);
        return built switch
        {
            byte[] bytes => await RemoteAsync(bytes),
            HostingError error => Error(error.Message),
        };
    }

    internal static bool TryReadRemote(out Uri endpoint, out string projectId, out string token)
    {
        projectId = Environment.GetEnvironmentVariable("TS_PROJECT_ID") ?? "";
        token = Environment.GetEnvironmentVariable("TS_API_KEY") ?? "";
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

    private static async Task<string> ReadNameAsync(string directory, CancellationToken ct)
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

    private static async Task<int> SaveAsync(string directory, string name, byte[] bytes, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetFullPath(directory), "bin", name + ".wasm");
        await AppBuild.SaveAsync(file, bytes, ct);
        Console.WriteLine($"{file}  {bytes.Length} bytes  {AppBundles.Digest(bytes)}");
        return 0;
    }

    internal static int Error(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
