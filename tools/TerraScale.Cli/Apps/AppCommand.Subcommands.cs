using System.Globalization;
using TerraScale;
using HostingOrigins = TerraScale.Hosting.AppOrigins;

namespace TerraScale.Cli.Apps;

internal static partial class AppCommand
{
    private static async Task<int> RunSecretsAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (args.Length == 0 || args[0] is "list")
        {
            var slice = args.Length > 0 ? args[1..] : args;
            if (!TryParseArgs(slice, ["json"], ["name"], out var listPos, out var listOpts, out var listErr) || listPos.Count > 1)
            {
                return AppCliOutput.WriteError(listErr ?? "Run ts app secrets list [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var listApp = await ResolveAppNameAsync(listPos.FirstOrDefault(), listOpts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
            if (listApp is null)
            {
                return AppExitCodes.Usage;
            }

            if (!TryConnect(json, out var listClient, out var listProject, out var listExit))
            {
                return listExit;
            }

            using (listClient)
            {
                return await AppManageCommands.SecretsListAsync(listClient.Apps, listProject, listApp, json, ct).ConfigureAwait(false);
            }
        }

        var action = args[0];
        var tail = args[1..];
        if (action == "get")
        {
            if (!TryParseArgs(tail, ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app secrets get NAME [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.SecretsGetAsync(client.Apps, projectId, appName, pos[0], json, ct).ConfigureAwait(false);
            }
        }

        if (action == "set")
        {
            if (tail.Any(static a => a.StartsWith("--value", StringComparison.Ordinal) || a.StartsWith("--password=", StringComparison.Ordinal) || a == "--password"))
            {
                return AppCliOutput.WriteError("Never pass secret values or passwords as CLI arguments; they leak into shell history. Use --stdin, --file, or the hidden prompt (and --password-file or --password-stdin for pkcs12).", json, "insecure_argument", exitCode: AppExitCodes.Usage);
            }

            if (!TryParseArgs(tail, ["json", "stdin", "password-stdin"], ["name", "kind", "file", "password-file"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app secrets set NAME [app] [--name APP] [--kind text|pem|pkcs12] [--file PATH | --stdin] [--password-file PATH | --password-stdin] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.SecretsSetAsync(
                    client.Apps,
                    projectId,
                    appName,
                    pos[0],
                    opts.GetValueOrDefault("--kind", "text"),
                    opts.GetValueOrDefault("--file"),
                    opts.ContainsKey("--stdin"),
                    opts.GetValueOrDefault("--password-file"),
                    opts.ContainsKey("--password-stdin"),
                    json,
                    ct).ConfigureAwait(false);
            }
        }

        if (action is "delete" or "rm")
        {
            if (!TryParseArgs(tail, ["json", "yes"], ["name"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app secrets delete NAME [app] [--name APP] --yes [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            if (!opts.ContainsKey("--yes"))
            {
                return AppCliOutput.WriteError("Deleting a secret may break the running app. Pass --yes to confirm.", json, "confirmation_required", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.SecretsDeleteAsync(client.Apps, projectId, appName, pos[0], json, ct).ConfigureAwait(false);
            }
        }

        return AppCliOutput.WriteError($"Unknown secrets command '{action}'. Use list, get, set or delete.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
    }

    private static async Task<int> RunLogsAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json", "follow", "-f"], ["name", "limit", "level", "kind", "cursor", "tenant"], out var pos, out var opts, out var err) || pos.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app logs [app] [--name APP] [-f|--follow] [--tenant ID] [--limit N] [--level debug|info|warn|error] [--kind request|guest] [--cursor CURSOR] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        int? limit = null;
        if (opts.TryGetValue("--limit", out var rawLimit))
        {
            if (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 1000)
            {
                return AppCliOutput.WriteError("Option --limit must be an integer between 1 and 1000.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            limit = parsed;
        }

        if (!AppLogFormatting.TryParseLevel(opts.GetValueOrDefault("--level"), out var level))
        {
            return AppCliOutput.WriteError("Option --level must be debug, info, warn or error.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (!AppLogFormatting.TryParseKind(opts.GetValueOrDefault("--kind"), out var kind))
        {
            return AppCliOutput.WriteError("Option --kind must be request or guest.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(pos.FirstOrDefault(), opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
        {
            return exit;
        }

        var filter = new AppLogFilter
        {
            TenantId = opts.GetValueOrDefault("--tenant"),
            Limit = limit,
            Cursor = opts.GetValueOrDefault("--cursor"),
            Level = level,
            Kind = kind,
        };
        var follow = opts.ContainsKey("--follow") || opts.ContainsKey("-f");
        using (client)
        {
            return await AppManageCommands.LogsAsync(client.Apps, projectId, appName, filter, follow, json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunPreviewAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (args.Length > 0 && args[0] == "list")
        {
            if (!TryParseArgs(args[1..], ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count > 1)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app preview list [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.FirstOrDefault(), opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.PreviewsListAsync(client.Apps, projectId, appName, json, ct).ConfigureAwait(false);
            }
        }

        if (args.Length > 0 && args[0] == "get")
        {
            if (!TryParseArgs(args[1..], ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app preview get VERSION [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.PreviewGetAsync(client.Apps, projectId, appName, pos[0], json, ct).ConfigureAwait(false);
            }
        }

        if (args.Length > 0 && args[0] is "delete" or "rm")
        {
            if (!TryParseArgs(args[1..], ["json", "yes"], ["name"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app preview delete VERSION [app] [--name APP] --yes [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            if (!opts.ContainsKey("--yes"))
            {
                return AppCliOutput.WriteError("Deleting a preview removes its URL. Pass --yes to confirm.", json, "confirmation_required", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.PreviewDeleteAsync(client.Apps, projectId, appName, pos[0], json, ct).ConfigureAwait(false);
            }
        }

        var slice = args.Length > 0 && args[0] == "create" ? args[1..] : args;
        var dbOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        var bucketOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        var filtered = new List<string>(slice.Length);
        for (var i = 0; i < slice.Length; i++)
        {
            var token = slice[i];
            Program.SplitOption(token, out var flag, out var inline);
            if (flag is "--db" or "--bucket")
            {
                string value;
                if (inline is not null)
                {
                    value = inline;
                }
                else if (i + 1 < slice.Length)
                {
                    value = slice[++i];
                }
                else
                {
                    return AppCliOutput.WriteError($"Option '{flag}' requires BINDING=NAME.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                var eq = value.IndexOf('=');
                if (eq <= 0 || eq == value.Length - 1)
                {
                    return AppCliOutput.WriteError($"Option '{flag}' must use BINDING=NAME.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                var target = flag == "--db" ? dbOverrides : bucketOverrides;
                target[value[..eq]] = value[(eq + 1)..];
                continue;
            }

            filtered.Add(token);
        }

        if (!TryParseArgs([.. filtered], ["json", "no-build"], ["name", "wasm", "expected-version"], out var createPos, out var createOpts, out var createErr) || createPos.Count > 1)
        {
            return AppCliOutput.WriteError(createErr ?? "Run ts app preview [create] [folder] [--name APP] [--wasm FILE] [--no-build] [--db BIND=NAME] [--bucket BIND=NAME] [--expected-version SHA] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var expected = createOpts.GetValueOrDefault("--expected-version");
        if (expected is not null && !HostingOrigins.IsValidVersion(expected))
        {
            return AppCliOutput.WriteError("Option --expected-version must be a 64-character lowercase SHA-256.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (!TryConnect(json, out var createClient, out var createProject, out var createExit))
        {
            return createExit;
        }

        using (createClient)
        {
            var req = new AppDeployRequest(
                createPos.Count == 1 ? createPos[0] : ".",
                createOpts.GetValueOrDefault("--name"),
                createOpts.GetValueOrDefault("--wasm"),
                expected,
                CreateOnly: false,
                NoBuild: createOpts.ContainsKey("--no-build"),
                StreamBuildOutput: !json,
                ShowProgress: !json);
            return await AppDeployCommand.PreviewCreateAsync(createClient.Apps, createProject, req, dbOverrides, bucketOverrides, json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunPromoteAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (!TryParseArgs(args, ["json", "no-auto-rollback"], ["name", "expected-version"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app promote VERSION [app] [--name APP] [--expected-version SHA] [--no-auto-rollback] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var expected = opts.GetValueOrDefault("--expected-version");
        if (expected is not null && !HostingOrigins.IsValidVersion(expected))
        {
            return AppCliOutput.WriteError("Option --expected-version must be a 64-character lowercase SHA-256.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
            return await AppManageCommands.PromoteAsync(
                client.Apps,
                projectId,
                appName,
                pos[0],
                expected,
                autoRollback: !opts.ContainsKey("--no-auto-rollback"),
                json,
                ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunPinAsync(string[] args, bool json, CancellationToken ct)
    {
        if (!TryParseArgs(args, ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count is < 2 or > 3)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app pin TENANT VERSION [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(pos.Count == 3 ? pos[2] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
            return await AppPlatformCommands.PinAsync(client.Apps, projectId, appName, pos[0], pos[1], json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunUnpinAsync(string[] args, bool json, CancellationToken ct)
    {
        if (!TryParseArgs(args, ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app unpin TENANT [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
            return await AppPlatformCommands.UnpinAsync(client.Apps, projectId, appName, pos[0], json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunPinsAsync(string[] args, bool json, CancellationToken ct)
    {
        if (!TryParseArgs(args, ["json"], ["name", "tenant", "cursor", "limit"], out var pos, out var opts, out var err) || pos.Count > 1)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app pins [app] [--tenant TENANT] [--cursor CURSOR] [--limit N] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        int? limit = null;
        if (opts.TryGetValue("--limit", out var rawLimit))
        {
            if (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 200)
            {
                return AppCliOutput.WriteError("Option --limit must be an integer between 1 and 200.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            limit = parsed;
        }

        var appName = await ResolveAppNameAsync(pos.FirstOrDefault(), opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (appName is null)
        {
            return AppExitCodes.Usage;
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
        {
            return exit;
        }

        var tenant = opts.GetValueOrDefault("--tenant");
        using (client)
        {
            if (!string.IsNullOrWhiteSpace(tenant))
            {
                return await AppPlatformCommands.GetPinAsync(client.Apps, projectId, appName, tenant, json, ct).ConfigureAwait(false);
            }

            return await AppPlatformCommands.ListPinsAsync(client.Apps, projectId, appName, opts.GetValueOrDefault("--cursor"), limit, json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunQueuesAsync(string[] args, bool json, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] == "list")
        {
            var slice = args.Length > 0 ? args[1..] : args;
            if (!TryParseArgs(slice, ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count > 1)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app queues [list] [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.FirstOrDefault(), opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppQueuesCommands.ListAsync(client.Apps, projectId, appName, json, ct).ConfigureAwait(false);
            }
        }

        var action = args[0];
        var tail = args[1..];
        if (action == "failed")
        {
            if (!TryParseArgs(tail, ["json", "payload"], ["name", "limit", "cursor"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app queues failed QUEUE [app] [--name APP] [--limit N] [--cursor CURSOR] [--payload] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var limit = 50;
            if (opts.TryGetValue("--limit", out var rawLimit)
                && (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 200))
            {
                return AppCliOutput.WriteError("Option --limit must be an integer between 1 and 200.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppQueuesCommands.FailedAsync(
                    client.Apps,
                    projectId,
                    appName,
                    pos[0],
                    limit,
                    opts.GetValueOrDefault("--cursor"),
                    opts.ContainsKey("--payload"),
                    json,
                    ct).ConfigureAwait(false);
            }
        }

        if (action == "retry")
        {
            if (!TryParseArgs(tail, ["json", "all"], ["name"], out var pos, out var opts, out var err) || pos.Count < 1)
            {
                return AppCliOutput.WriteError(err ?? "Run ts app queues retry QUEUE (ID... | --all) [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var retryAll = opts.ContainsKey("--all");
            var ids = pos.Skip(1).ToArray();
            if (!retryAll && ids.Length == 0)
            {
                return AppCliOutput.WriteError("Pass one or more message IDs or --all.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            if (retryAll && ids.Length > 0)
            {
                return AppCliOutput.WriteError("Pass either message IDs or --all, not both.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppQueuesCommands.RetryAsync(client.Apps, projectId, appName, pos[0], ids, retryAll, json, ct).ConfigureAwait(false);
            }
        }

        return AppCliOutput.WriteError($"Unknown queues command '{action}'. Use list, failed or retry.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
    }

    private static async Task<int> RunRegistryAsync(string[] args, bool json, CancellationToken ct)
    {
        if (!TryParseArgs(args, ["json"], ["tenant", "user-id"], out var pos, out var opts, out var err) || pos.Count > 0)
        {
            return AppCliOutput.WriteError(err ?? "Run ts app registry [--tenant TENANT] [--user-id ID] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
        {
            return exit;
        }

        using (client)
        {
            return await AppPlatformCommands.RegistryAsync(client.Apps, projectId, opts.GetValueOrDefault("--tenant"), opts.GetValueOrDefault("--user-id"), json, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunAssetsAsync(string[] args, bool json, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is not ("deploy" or "list" or "rollback"))
        {
            return AppCliOutput.WriteError("Run ts app assets deploy|list|rollback <bundle> [folder] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var action = args[0];
        var tail = args[1..];
        if (!TryConnect(json, out var client, out var projectId, out var exit))
        {
            return exit;
        }

        using (client)
        {
            if (action == "deploy")
            {
                if (!TryParseArgs(tail, ["json", "create-only"], ["expected-version"], out var dp, out var opts, out var err) || dp.Count is < 1 or > 2)
                {
                    return AppCliOutput.WriteError(err ?? "Run ts app assets deploy BUNDLE [folder] [--expected-version SHA] [--create-only] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                return await AppPlatformCommands.AssetsDeployAsync(
                    client.Apps,
                    projectId,
                    dp[0],
                    dp.Count == 2 ? dp[1] : ".",
                    opts.GetValueOrDefault("--expected-version"),
                    opts.ContainsKey("--create-only"),
                    json,
                    ct).ConfigureAwait(false);
            }

            if (action == "list")
            {
                if (!TryParseArgs(tail, ["json"], ["version", "prefix", "limit"], out var lp, out var opts, out var err) || lp.Count > 1)
                {
                    return AppCliOutput.WriteError(err ?? "Run ts app assets list [BUNDLE] [--version V] [--prefix P] [--limit N] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                if (lp.Count == 0)
                {
                    return await AppPlatformCommands.AssetsListBundlesAsync(client.Apps, projectId, json, ct).ConfigureAwait(false);
                }

                var limit = 100;
                if (opts.TryGetValue("--limit", out var rawLimit)
                    && (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 1000))
                {
                    return AppCliOutput.WriteError("Option --limit must be an integer between 1 and 1000.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
                }

                return await AppPlatformCommands.AssetsListFilesAsync(
                    client.Apps,
                    projectId,
                    lp[0],
                    opts.GetValueOrDefault("--version"),
                    opts.GetValueOrDefault("--prefix"),
                    limit,
                    json,
                    ct).ConfigureAwait(false);
            }

            if (!TryParseArgs(tail, ["json"], ["version", "expected-version"], out var rp, out var rOpts, out var rErr) || rp.Count != 1)
            {
                return AppCliOutput.WriteError(rErr ?? "Run ts app assets rollback BUNDLE [--version V] [--expected-version SHA] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            return await AppPlatformCommands.AssetsRollbackAsync(
                client.Apps,
                projectId,
                rp[0],
                rOpts.GetValueOrDefault("--version"),
                rOpts.GetValueOrDefault("--expected-version"),
                json,
                ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> RunTracesAsync(string[] args, bool json, CancellationToken ct)
    {
        if (!TryParseArgs(args, ["json"], ["name", "tenant"], out var pos, out var opts, out var error) || pos.Count > 1)
        {
            return AppCliOutput.WriteError(error ?? "Run ts app traces [app] [--name APP] [--tenant ID] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var app = await ResolveAppNameAsync(pos.FirstOrDefault(), opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
        if (app is null)
        {
            return AppExitCodes.Usage;
        }

        if (!TryConnect(json, out var client, out var projectId, out var exit))
        {
            return exit;
        }

        using (client)
        {
            var filter = new AppTraceListFilter(TenantId: opts.GetValueOrDefault("--tenant"));
            var outcome = await client.Apps.ListTracesAsync(projectId, app, filter, ct).ConfigureAwait(false);
            return outcome switch
            {
                ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "traces", json),
                AppTraceListResponse response => WriteTraces(response, json),
            };
        }
    }

    private static int WriteTraces(AppTraceListResponse response, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(response);
        }

        foreach (var trace in response.Items)
        {
            Console.WriteLine($"{trace.StartedAt:O}  {trace.TraceId}  {trace.TenantId ?? "-"}  {trace.Method} {trace.Route}  {trace.Status}  {trace.DurationMs:F2} ms");
        }

        return AppExitCodes.Ok;
    }

    private static async Task<int> RunIssuesAsync(string[] args, bool json, CancellationToken ct)
    {
        if (args.Length > 0 && args[0] == "show")
        {
            if (!TryParseArgs(args[1..], ["json"], ["name"], out var sp, out var sOpts, out var sErr) || sp.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(sErr ?? "Run ts app issues show ID [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var showApp = await ResolveAppNameAsync(sp.Count == 2 ? sp[1] : null, sOpts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
            if (showApp is null)
            {
                return AppExitCodes.Usage;
            }

            if (!TryConnect(json, out var showClient, out var showProject, out var showExit))
            {
                return showExit;
            }

            using (showClient)
            {
                return await AppPlatformCommands.IssueShowAsync(showClient.Apps, showProject, showApp, sp[0], json, ct).ConfigureAwait(false);
            }
        }

        var slice = args.Length > 0 && args[0] == "list" ? args[1..] : args;
        if (!TryParseArgs(slice, ["json"], ["name", "state", "limit", "tenant"], out var lp, out var lOpts, out var lErr) || lp.Count > 1)
        {
            return AppCliOutput.WriteError(lErr ?? "Run ts app issues [list] [app] [--name APP] [--tenant ID] [--state open|resolved|ignored] [--limit N] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var status = lOpts.GetValueOrDefault("--state", "open");
        if (status is not ("open" or "resolved" or "ignored"))
        {
            return AppCliOutput.WriteError("Option --state must be open, resolved or ignored.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var limit = 25;
        if (lOpts.TryGetValue("--limit", out var rawLimit)
            && (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100))
        {
            return AppCliOutput.WriteError("Option --limit must be an integer between 1 and 100.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var appName = await ResolveAppNameAsync(lp.FirstOrDefault(), lOpts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
            return await AppPlatformCommands.IssuesListAsync(client.Apps, projectId, appName, status, limit, lOpts.GetValueOrDefault("--tenant"), json, ct).ConfigureAwait(false);
        }
    }
}
