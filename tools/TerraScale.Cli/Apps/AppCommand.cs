using System.Globalization;
using TerraScale;
using HostingOrigins = TerraScale.Hosting.AppOrigins;

namespace TerraScale.Cli.Apps;

internal static partial class AppCommand
{
    private const string HelpText = """
        TerraScale ABI v2 apps (terrascale.app.json)

        ts app new <name> [--template ID] [--dir FOLDER]
        ts app ci github [folder] [--template go|ts|rust|ID] [--output PATH]
        ts app dev [folder] [--name APP] [--port PORT] [--no-watch] [--no-logs]
        ts app deploy [folder] [--name APP] [--wasm FILE] [--no-build] [--create-databases] [--create-only] [--expected-version SHA] [--json]
        ts app list [--json]
        ts app status [app] [--name APP] [--json]
        ts app rollback [app] [--name APP] [--version SHA] [--expected-version SHA] [--json]
        ts app delete APP --yes [--json]
        ts app routes [list] [app] [--name APP] [--json]
        ts app secrets list [app] [--name APP] [--json]
        ts app secrets get NAME [app] [--name APP] [--json]
        ts app secrets set NAME [app] [--name APP] [--kind text|pem|pkcs12] [--file PATH | --stdin] [--password-file PATH | --password-stdin] [--json]
        ts app secrets delete NAME [app] [--name APP] --yes [--json]
        ts app logs [app] [--name APP] [-f|--follow] [--tenant ID] [--limit N] [--level debug|info|warn|error] [--kind request|guest] [--cursor CURSOR] [--json]
        ts app preview [create] [folder] [--name APP] [--wasm FILE] [--no-build] [--db BIND=NAME] [--bucket BIND=NAME] [--expected-version SHA] [--json]
        ts app preview list [app] [--name APP] [--json]
        ts app preview get VERSION [app] [--name APP] [--json]
        ts app preview delete VERSION [app] [--name APP] --yes [--json]
        ts app promote VERSION [app] [--name APP] [--expected-version SHA] [--no-auto-rollback] [--json]
        ts app pin TENANT VERSION [app] [--name APP] [--json]
        ts app unpin TENANT [app] [--name APP] [--json]
        ts app pins [app] [--tenant TENANT] [--cursor CURSOR] [--limit N] [--name APP] [--json]
        ts app registry [--tenant TENANT] [--user-id ID] [--json]
        ts app queues [list] [app] [--name APP] [--json]
        ts app queues failed QUEUE [app] [--name APP] [--limit N] [--cursor CURSOR] [--payload] [--json]
        ts app queues retry QUEUE (ID... | --all) [--name APP] [--json]
        ts app assets deploy BUNDLE [folder] [--expected-version SHA] [--create-only] [--json]
        ts app assets list [BUNDLE] [--version V] [--prefix P] [--limit N] [--json]
        ts app assets rollback BUNDLE [--version V] [--expected-version SHA] [--json]
        ts app traces [app] [--name APP] [--tenant ID] [--json]
        ts app issues [list] [app] [--name APP] [--tenant ID] [--state open|resolved|ignored] [--limit N] [--json]
        ts app issues show ID [app] [--name APP] [--json]

        Local CLI settings (build command, watch globs, default port) live in
        terrascale.dev.json and are never uploaded. Set devBuild to override build
        only for ts app dev. Without devBuild, ts app dev uses build.
        On loopback, dev creates the main database and missing collections listed
        in collections. Deploy asks before creating missing resources. Use
        --create-databases for non-interactive setup.
        Secret values are read from
        --file, --stdin or a hidden terminal prompt, never from CLI arguments.
        Remote commands use TS_API_URL, TS_PROJECT_ID and TS_API_KEY.
        Exit codes: 0 ok, 1 error, 2 usage, 3 auth, 4 not found, 5 conflict, 6 limit, 7 unavailable, 130 canceled.
        """;

    internal static int WriteHelp()
    {
        Console.WriteLine(HelpText);
        return AppExitCodes.Ok;
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length < 2 || args[1] is "help" or "--help" or "-h")
        {
            return WriteHelp();
        }

        var sub = args[1];
        if (sub != "new" && args.Skip(2).Any(static a => a is "--help" or "-h"))
        {
            return WriteHelp();
        }

        var rest = args.AsSpan(2).ToArray();
        var json = rest.Contains("--json", StringComparer.Ordinal);
        try
        {
            return sub switch
            {
                "new" => await AppNewCommand.RunNewAsync(rest, ct).ConfigureAwait(false),
                "ci" => await AppNewCommand.RunCiAsync(rest, ct).ConfigureAwait(false),
                "dev" => await RunDevAsync(rest, ct).ConfigureAwait(false),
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
                _ => AppCliOutput.WriteError($"Unknown app command '{sub}'. Run ts app help.", json, "unknown_command", exitCode: AppExitCodes.Usage),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return AppExitCodes.Canceled;
        }
    }

    private static async Task<int> RunDevAsync(string[] args, CancellationToken ct)
    {
        if (!TryParseArgs(args, ["no-watch", "no-logs"], ["name", "port"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app dev [folder] [--name APP] [--port PORT] [--no-watch] [--no-logs].", json: false, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        int? port = null;
        if (options.TryGetValue("--port", out var rawPort))
        {
            if (!int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 65535)
            {
                return AppCliOutput.WriteError("Option --port must be between 1 and 65535.", json: false, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            port = parsed;
        }

        var directory = positionals.Count == 1 ? positionals[0] : ".";
        return await AppDevCommand.RunAsync(
            directory,
            options.GetValueOrDefault("--name"),
            port,
            watch: !options.ContainsKey("--no-watch"),
            noLogs: options.ContainsKey("--no-logs"),
            ct).ConfigureAwait(false);
    }

    private static async Task<int> RunDeployAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json", "no-build", "create-only", "create-databases"], ["name", "wasm", "expected-version"], out var positionals, out var options, out var err) || positionals.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app deploy [folder] [--name APP] [--wasm FILE] [--no-build] [--create-databases] [--create-only] [--expected-version SHA] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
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

        if (!TryConnect(json, out var client, out var projectId, out var endpoint, out var token, out var connectExit))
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
                Endpoint: endpoint,
                Token: token);
            var loaded = await AppProjectLoader.LoadAsync(req.Directory, req.WasmOverride is null, ct).ConfigureAwait(false);
            if (loaded is TerraScale.Hosting.HostingError error)
            {
                return AppCliOutput.WriteHostingError(error, json);
            }
            if (loaded is LoadedAppProject project)
            {
                var setup = await AppDatabaseSetup.EnsureAsync(client, projectId, project,
                    options.ContainsKey("--create-databases"), json, local: false, ct).ConfigureAwait(false);
                if (setup != AppExitCodes.Ok)
                {
                    return setup;
                }
            }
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
            return AppCliOutput.WriteError(err ?? "Run ts app list [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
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
            return AppCliOutput.WriteError(err ?? "Run ts app status [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(positionals.FirstOrDefault(), options.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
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
            return AppCliOutput.WriteError(err ?? "Run ts app rollback [app] [--name APP] [--version SHA] [--expected-version SHA] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var version = options.GetValueOrDefault("--version");
        var expected = options.GetValueOrDefault("--expected-version");
        if ((version is not null && !HostingOrigins.IsValidVersion(version))
            || (expected is not null && !HostingOrigins.IsValidVersion(expected)))
        {
            return AppCliOutput.WriteError("Use a full 64-character lowercase SHA-256 version from ts app status.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(positionals.FirstOrDefault(), options.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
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
            return AppCliOutput.WriteError(err ?? "Run ts app delete APP --yes [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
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

        if (!TryConnect(json, out var client, out var projectId, out var exit))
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
            return AppCliOutput.WriteError(err ?? "Run ts app routes [list] [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(positionals.FirstOrDefault(), options.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
        {
            return exit;
        }

        using (client)
        {
            return await AppManageCommands.RoutesListAsync(client.Apps, projectId, appName, json, ct).ConfigureAwait(false);
        }
    }

    private static bool TryConnect(bool json, out TerraScaleClient client, out string projectId, out int exitCode) =>
        TryConnect(json, out client, out projectId, out _, out _, out exitCode);

    private static bool TryConnect(bool json, out TerraScaleClient client, out string projectId, out Uri endpoint, out string token, out int exitCode)
    {
        if (!Program.TryReadRemote(out endpoint, out projectId, out token))
        {
            client = null!;
            exitCode = AppCliOutput.WriteError(
                "Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_API_KEY.",
                json,
                "configuration",
                exitCode: AppExitCodes.Auth);
            return false;
        }

        client = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = endpoint,
            Token = token,
            MaxAttempts = 1,
        });
        exitCode = 0;
        return true;
    }

    private static async ValueTask<string?> ResolveAppNameAsync(string? positional, string? optionName, bool json, CancellationToken ct)
    {
        var resolved = positional ?? optionName ?? await AppProjectLoader.TryReadManifestNameAsync(Directory.GetCurrentDirectory(), ct).ConfigureAwait(false);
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
                error = $"Unknown option '{flag}'.";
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
