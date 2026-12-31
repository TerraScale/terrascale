using System.Diagnostics;
using System.Globalization;
using TerraScale;
using TerraScale.Cli.Auth;
using HostingOrigins = TerraScale.Hosting.AppOrigins;

namespace TerraScale.Cli.Apps;

internal static partial class AppCommand
{
    internal const string HelpText = """
        TerraScale apps

        ts new <name> [--template ID] [--dir FOLDER] [--json]
        ts ci github [folder] [--json]
        ts dev [folder] [--name APP] [--port PORT] [--no-watch] [--no-logs] [--json]
        ts build [folder] [--language ID] [--no-cache] [--json]
        ts deploy [folder] [--name APP] [--wasm FILE] [--no-build] [--no-cache] [--language ID] [--no-check] [--create-databases] [--create-only] [--expected-version SHA] [--json]
        ts list [--json]
        ts status [app] [--name APP] [--json]
        ts rollback [app] [--name APP] [--version SHA] [--expected-version SHA] [--json]
        ts delete APP --yes [--json]
        ts routes [list] [app] [--name APP] [--json]
        ts secrets list [app] [--preview] [--name APP] [--json]
        ts secrets get NAME [app] [--preview] [--name APP] [--json]
        ts secrets set NAME [app] [--preview] [--name APP] [--kind text|pem|pkcs12] [--file PATH | --stdin] [--password-file PATH | --password-stdin] [--json]
        ts secrets delete NAME [app] [--preview] [--name APP] --yes [--json]
        ts logs [app] [--name APP] [-f|--follow] [--tenant ID] [--limit N] [--level debug|info|warn|error] [--kind request|guest] [--cursor CURSOR] [--json]
        ts preview [create] [folder] [--key KEY] [--data empty|copy|live] [--refresh-data] [--name APP] [--wasm FILE] [--no-build] [--no-cache] [--language ID] [--db BIND=NAME] [--bucket BIND=NAME] [--expected-version SHA] [--json]
        ts preview list [app] [--name APP] [--json]
        ts preview get VERSION [app] [--name APP] [--json]
        ts preview delete VERSION|--key KEY [app] [--name APP] --yes [--json]
        ts promote VERSION [app] [--name APP] [--expected-version SHA] [--no-auto-rollback] [--json]
        ts pin TENANT VERSION [app] [--name APP] [--json]
        ts unpin TENANT [app] [--name APP] [--json]
        ts pins [app] [--tenant TENANT] [--cursor CURSOR] [--limit N] [--name APP] [--json]
        ts registry [--tenant TENANT] [--user-id ID] [--json]
        ts queues [list] [app] [--name APP] [--json]
        ts queues failed QUEUE [app] [--name APP] [--limit N] [--cursor CURSOR] [--payload] [--json]
        ts queues retry QUEUE (ID... | --all) [--name APP] [--json]
        ts assets deploy BUNDLE [folder] [--expected-version SHA] [--create-only] [--json]
        ts assets list [BUNDLE] [--version V] [--prefix P] [--limit N] [--json]
        ts assets rollback BUNDLE [--version V] [--expected-version SHA] [--json]
        ts traces [app] [--name APP] [--tenant ID] [--json]
        ts issues [list] [app] [--name APP] [--tenant ID] [--state open|resolved|ignored] [--limit N] [--json]
        ts issues show ID [app] [--name APP] [--json]

        Local CLI settings (build command, watch globs, default port) live in
        terrascale.dev.json and are never uploaded. Set devBuild to override build
        only for ts dev. Without devBuild, ts dev uses build.
        On loopback, dev creates the main database and missing collections listed
        in collections. Deploy asks before creating missing resources. Use
        --create-databases for non-interactive setup.
        Secret values are read from
        --file, --stdin or a hidden terminal prompt, never from CLI arguments.
        Run ts login or set TS_API_URL, TS_PROJECT_ID and TS_API_KEY.
        Exit codes: 0 ok, 1 error, 2 usage, 3 auth, 4 not found, 5 conflict, 6 limit, 7 unavailable, 130 canceled.
        """;

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (args.Length < 2 || args[1] is "help" or "--help" or "-h" or "--json")
        {
            return Program.Print(HelpText, json);
        }

        var sub = args[1];
        var rest = args[2..];
        if (sub is "new" or "build" && rest.Any(static a => a == "--name" || a.StartsWith("--name=", StringComparison.Ordinal)))
        {
            var hint = sub == "new" ? "Run ts new NAME --dir FOLDER." : "Set the app name in terrascale.app.json or use ts deploy --name APP.";
            return AppCliOutput.WriteError(hint, json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }
        if (sub != "new" && rest.Any(static a => a is "--help" or "-h"))
        {
            var usage = HelpText.Split('\n').Where(line => line.StartsWith($"ts {sub} ", StringComparison.Ordinal));
            var help = string.Join(Environment.NewLine, usage);
            if (help.Length != 0)
            {
                return Program.Print(help, json);
            }
        }

        try
        {
            return sub switch
            {
                "new" => await AppNewCommand.RunNewAsync(rest, ct).ConfigureAwait(false),
                "ci" => await AppNewCommand.RunCiAsync(rest, ct).ConfigureAwait(false),
                "dev" => await RunDevAsync(rest, ct).ConfigureAwait(false),
                "build" => await RunBuildAsync(rest, json, ct),
                "deploy" => await RunDeployAsync(rest, ct).ConfigureAwait(false),
                "list" => await RunListAsync(rest, ct).ConfigureAwait(false),
                "status" => await RunStatusAsync(rest, ct).ConfigureAwait(false),
                "rollback" => await RunRollbackAsync(rest, ct).ConfigureAwait(false),
                "delete" => await RunDeleteAsync(rest, ct).ConfigureAwait(false),
                "routes" => await RunRoutesAsync(rest, ct).ConfigureAwait(false),
                "secrets" => await RunSecretsAsync(rest, ct).ConfigureAwait(false),
                "logs" => await RunLogsAsync(rest, ct).ConfigureAwait(false),
                "preview" => await RunPreviewAsync(rest, ct).ConfigureAwait(false),
                "promote" => await RunPromoteAsync(rest, ct).ConfigureAwait(false),
                "pin" => await RunPinAsync(rest, json, ct).ConfigureAwait(false),
                "unpin" => await RunUnpinAsync(rest, json, ct).ConfigureAwait(false),
                "pins" => await RunPinsAsync(rest, json, ct).ConfigureAwait(false),
                "registry" => await RunRegistryAsync(rest, json, ct).ConfigureAwait(false),
                "queues" => await RunQueuesAsync(rest, json, ct).ConfigureAwait(false),
                "assets" => await RunAssetsAsync(rest, json, ct).ConfigureAwait(false),
                "traces" => await RunTracesAsync(rest, json, ct).ConfigureAwait(false),
                "issues" => await RunIssuesAsync(rest, json, ct).ConfigureAwait(false),
                _ => AppCliOutput.WriteError($"Unknown app command '{sub}'. Run ts help all.", json, "unknown_command", exitCode: AppExitCodes.Usage),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return AppExitCodes.Canceled;
        }
    }

    private sealed class JsonLinesWriter(TextWriter target, string stream) : TextWriter
    {
        public override System.Text.Encoding Encoding => target.Encoding;

        public override void WriteLine(string? value) =>
            target.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { stream, message = value }, Program.CompactJson));

        public override void WriteLine() => WriteLine("");
    }

    private static async Task<int> RunJsonLinesAsync(Func<Task<int>> run)
    {
        var stdout = Console.Out;
        var stderr = Console.Error;
        try
        {
            Console.SetOut(new JsonLinesWriter(stdout, "stdout"));
            Console.SetError(new JsonLinesWriter(stderr, "stderr"));
            return await run();
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    private static async Task<int> RunDevAsync(string[] args, CancellationToken ct)
    {
        if (!TryParseArgs(args, ["json", "no-watch", "no-logs"], ["name", "port"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts dev [folder] [--name APP] [--port PORT] [--no-watch] [--no-logs].", args.Contains("--json", StringComparer.Ordinal), "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        int? port = null;
        if (options.TryGetValue("--port", out var rawPort))
        {
            if (!int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 65535)
            {
                return AppCliOutput.WriteError("Option --port must be between 1 and 65535.", args.Contains("--json", StringComparer.Ordinal), "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            port = parsed;
        }

        var directory = positionals.Count == 1 ? positionals[0] : ".";
        Task<int> Run() => AppDevCommand.RunAsync(
            directory,
            options.GetValueOrDefault("--name"),
            port,
            watch: !options.ContainsKey("--no-watch"),
            noLogs: options.ContainsKey("--no-logs"),
            ct);
        return options.ContainsKey("--json") ? await RunJsonLinesAsync(Run) : await Run();
    }

    private static async Task<int> RunBuildAsync(string[] args, bool json, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (!TryParseArgs(args, ["json", "no-cache"], ["language"], out var folders, out var options, out var error) || folders.Count > 1)
        {
            return AppCliOutput.WriteError(error ?? "Run ts build [folder] [--language ID] [--no-cache] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var request = new AppDeployRequest(
            folders.FirstOrDefault() ?? ".", null, null, null,
            CreateOnly: false, NoBuild: false, StreamBuildOutput: !json, ShowProgress: !json,
            NoCache: options.ContainsKey("--no-cache"), Language: options.GetValueOrDefault("--language"), Started: started);
        return await AppDeployCommand.BuildAsync(request, json, ct);
    }

    private static async Task<int> RunDeployAsync(string[] args, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json", "no-build", "create-only", "create-databases", "no-cache", "no-check"], ["name", "wasm", "expected-version", "language"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts deploy [folder] [--name APP] [--wasm FILE] [--no-build] [--no-cache] [--language ID] [--no-check] [--create-databases] [--create-only] [--expected-version SHA] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var expected = options.GetValueOrDefault("--expected-version");
        var createOnly = options.ContainsKey("--create-only");
        if (createOnly && expected is not null)
        {
            return AppCliOutput.WriteError("Choose either --create-only or --expected-version.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (expected is not null && !HostingOrigins.IsValidVersion(expected))
        {
            return AppCliOutput.WriteError("Option --expected-version must be a 64-character lowercase SHA-256.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var (client, projectId, connection, connectExit) = await ConnectAsync(positionals.FirstOrDefault() ?? ".", json, ct);
        if (client is null)
        {
            return connectExit;
        }

        using (client)
        {
            var req = new AppDeployRequest(
                positionals.Count == 1 ? positionals[0] : ".",
                options.GetValueOrDefault("--name"),
                options.GetValueOrDefault("--wasm"),
                expected,
                createOnly,
                NoBuild: options.ContainsKey("--no-build"),
                StreamBuildOutput: !json,
                ShowProgress: !json,
                Endpoint: connection!.Endpoint,
                Token: connection.Token,
                NoCache: options.ContainsKey("--no-cache"),
                Language: options.GetValueOrDefault("--language"),
                NoCheck: options.ContainsKey("--no-check"),
                Client: connection.IsGitHub ? null : client,
                GitHub: connection.IsGitHub,
                CreateDatabases: options.ContainsKey("--create-databases"),
                Started: started);
            using var deployment = client.WithRequestOptions(AppDeployCommand.ReleaseOptions);
            return await AppDeployCommand.ExecuteAsync(deployment.Apps, projectId, req, ct).ConfigureAwait(false) switch
            {
                AppDeploySummary ok => AppDeployCommand.WriteSummary(ok, json),
                AppDeployFailure fail => AppCliOutput.WriteError(fail.Message, json, fail.Code, fail.RequestId, fail.ExitCode),
            };
        }
    }

    private static async Task<int> RunListAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json"], [], out var positionals, out _, out var err) || positionals.Count > 0)
        {
            return AppCliOutput.WriteError(err ?? "Run ts list [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var (client, projectId, _, exit) = await ConnectAsync(".", json, ct);
        if (client is null)
        {
            return exit;
        }

        using (client)
        {
            return await AppManageCommands.ListAsync(client.Apps, projectId, json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunStatusAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json"], ["name"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts status [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(positionals.FirstOrDefault(), options.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        var (client, projectId, _, exit) = await ConnectAsync(".", json, ct);
        if (client is null)
        {
            return exit;
        }

        using (client)
        {
            return await AppManageCommands.StatusAsync(client.Apps, projectId, appName, json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunRollbackAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json"], ["name", "version", "expected-version"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts rollback [app] [--name APP] [--version SHA] [--expected-version SHA] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var version = options.GetValueOrDefault("--version");
        var expected = options.GetValueOrDefault("--expected-version");
        if ((version is not null && !HostingOrigins.IsValidVersion(version))
            || (expected is not null && !HostingOrigins.IsValidVersion(expected)))
        {
            return AppCliOutput.WriteError("Use a full 64-character lowercase SHA-256 version from ts status.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(positionals.FirstOrDefault(), options.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        var (client, projectId, _, exit) = await ConnectAsync(".", json, ct);
        if (client is null)
        {
            return exit;
        }

        using (client)
        {
            return await AppManageCommands.RollbackAsync(client.Apps, projectId, appName, version, expected, json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunDeleteAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json", "yes"], ["name"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts delete APP --yes [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (!options.ContainsKey("--yes"))
        {
            return AppCliOutput.WriteError("Deleting an app removes its releases, secrets, jobs and blobs. Pass --yes to confirm.", json, "confirmation_required", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(positionals.FirstOrDefault(), options.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        var (client, projectId, _, exit) = await ConnectAsync(".", json, ct);
        if (client is null)
        {
            return exit;
        }

        using (client)
        {
            return await AppManageCommands.DeleteAsync(client.Apps, projectId, appName, json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunRoutesAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        var slice = args.Length > 0 && args[0] == "list" ? args[1..] : args;
        if (!TryParseArgs(slice, ["json"], ["name"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts routes [list] [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(positionals.FirstOrDefault(), options.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        var (client, projectId, _, exit) = await ConnectAsync(".", json, ct);
        if (client is null)
        {
            return exit;
        }

        using (client)
        {
            return await AppManageCommands.RoutesListAsync(client.Apps, projectId, appName, json, ct).ConfigureAwait(false);
        }
    }

    private static async ValueTask<(TerraScaleClient? Client, string Project, CliConnection? Connection, int Exit)> ConnectAsync(
        string directory, bool json, CancellationToken ct) =>
        await CliConnections.ResolveAsync(directory, Program.Interactive(json), ct) switch
        {
            CliConnection connection => (new TerraScaleClient(new TerraScaleClientOptions
            {
                BaseUrl = connection.Endpoint,
                Token = connection.Token,
                MaxAttempts = 1,
            }), connection.ProjectId, connection, AppExitCodes.Ok),
            CliAuthFailure failure => (null, "", null, AppCliOutput.WriteError(failure.Message, json, failure.Code, exitCode: AppExitCodes.Auth)),
        };

    private static async ValueTask<string?> ResolveAppNameAsync(string? positional, string? optionName, bool json, CancellationToken ct)
    {
        var resolved = positional ?? optionName ?? await AppProjectLoader.TryReadManifestNameAsync(Directory.GetCurrentDirectory(), ct).ConfigureAwait(false)
            ?? AppStatic.SavedName(Directory.GetCurrentDirectory());
        if (string.IsNullOrWhiteSpace(resolved))
        {
            AppCliOutput.WriteError($"No {AppProjectLoader.ManifestFileName} found. Pass an app name or --name APP.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            return null;
        }

        if (!HostingOrigins.IsValidName(resolved))
        {
            AppCliOutput.WriteError("App name must be 1 to 32 lowercase ASCII letters, digits or hyphens.", json, "invalid_app", exitCode: AppExitCodes.Usage);
            return null;
        }

        return resolved;
    }

    private static bool TryParseArgs(
        string[] args,
        string[] toggles,
        string[] valued,
        out List<string> positionals,
        out Dictionary<string, string> options,
        out string? error)
    {
        positionals = [];
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith('-') || arg == "-")
            {
                positionals.Add(arg);
                continue;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            var key = flag.StartsWith('-') && !flag.StartsWith("--", StringComparison.Ordinal) ? flag : flag.TrimStart('-');
            var normalized = flag.StartsWith("--", StringComparison.Ordinal) ? flag : flag;
            if (toggles.Contains(key, StringComparer.Ordinal) || toggles.Contains(flag, StringComparer.Ordinal))
            {
                if (inlineValue is not null || !options.TryAdd(normalized, ""))
                {
                    error = $"Check argument '{arg}'.";
                    return false;
                }

                continue;
            }

            if (!valued.Contains(key, StringComparer.Ordinal))
            {
                error = flag switch
                {
                    "--preview" => "Run ts preview [folder] to publish a preview.",
                    "--database" or "--read-only" => "Configure database bindings and permissions in terrascale.app.json.",
                    "--rebuild" => "Use --no-cache to force a fresh build.",
                    _ => $"Unknown option '{flag}'. Run ts help all.",
                };
                return false;
            }

            string value;
            if (inlineValue is not null)
            {
                if (inlineValue.Length == 0)
                {
                    error = $"Option '{flag}' requires a value.";
                    return false;
                }

                value = inlineValue;
            }
            else
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                {
                    error = $"Option '{flag}' requires a value.";
                    return false;
                }

                value = args[++i];
            }

            if (!options.TryAdd(normalized, value))
            {
                error = $"Option '{flag}' can only be passed once.";
                return false;
            }
        }

        return true;
    }
}
