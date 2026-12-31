using TerraScale;
using HostingOrigins = TerraScale.Hosting.AppOrigins;

namespace TerraScale.Cli.Apps;

internal static partial class AppCommand
{
    private static async Task<int> RunPreviewAsync(string[] args, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (args.Length > 0 && args[0] == "list")
        {
            if (!TryParseArgs(args[1..], ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count > 1)
            {
                return AppCliOutput.WriteError(err ?? "Run ts preview list [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.FirstOrDefault(), opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.PreviewsListAsync(client.Apps, projectId, appName, json, ct).ConfigureAwait(false);
            }
        }

        if (args.Length > 0 && args[0] == "get")
        {
            if (!TryParseArgs(args[1..], ["json"], ["name"], out var pos, out var opts, out var err) || pos.Count is < 1 or > 2)
            {
                return AppCliOutput.WriteError(err ?? "Run ts preview get VERSION [app] [--name APP] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == 2 ? pos[1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                return await AppManageCommands.PreviewGetAsync(client.Apps, projectId, appName, pos[0], json, ct).ConfigureAwait(false);
            }
        }

        if (args.Length > 0 && args[0] is "delete" or "rm")
        {
            if (!TryParseArgs(args[1..], ["json", "yes"], ["name", "key"], out var pos, out var opts, out var err) || (opts.ContainsKey("--key") ? pos.Count > 1 : pos.Count is < 1 or > 2))
            {
                return AppCliOutput.WriteError(err ?? "Run ts preview delete VERSION|--key KEY [app] [--name APP] --yes [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
            }

            if (!opts.ContainsKey("--yes"))
            {
                return AppCliOutput.WriteError("Deleting a preview removes its URL. Pass --yes to confirm.", json, "confirmation_required", exitCode: AppExitCodes.Usage);
            }

            var appName = await ResolveAppNameAsync(pos.Count == (opts.ContainsKey("--key") ? 1 : 2) ? pos[^1] : null, opts.GetValueOrDefault("--name"), json, ct).ConfigureAwait(false);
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
                if (opts.GetValueOrDefault("--key") is { } key)
                {
                    return await client.Apps.DeletePreviewByKeyAsync(projectId, appName, key, ct) switch
                    {
                        DeletedAppPreviewResponse response => json ? AppCliOutput.WriteJson(response) : AppExitCodes.Ok,
                        ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "preview", json),
                    };
                }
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

        if (!TryParseArgs([.. filtered], ["json", "no-build", "no-cache", "refresh-data"], ["name", "wasm", "expected-version", "language", "key", "data"], out var createPos, out var createOpts, out var createErr) || createPos.Count > 1)
        {
            return AppCliOutput.WriteError(createErr ?? "Run ts preview [create] [folder] [--name APP] [--wasm FILE] [--no-build] [--no-cache] [--language ID] [--db BIND=NAME] [--bucket BIND=NAME] [--expected-version SHA] [--json].", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var expected = createOpts.GetValueOrDefault("--expected-version");
        if (expected is not null && !HostingOrigins.IsValidVersion(expected))
        {
            return AppCliOutput.WriteError("Option --expected-version must be a 64-character lowercase SHA-256.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        var (createClient, createProject, createConnection, createExit) = await ConnectAsync(createPos.FirstOrDefault() ?? ".", json, ct);
        if (createClient is null)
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
                ShowProgress: !json,
                NoCache: createOpts.ContainsKey("--no-cache"),
                Language: createOpts.GetValueOrDefault("--language"),
                Client: createConnection!.IsGitHub ? null : createClient,
                Started: started);
            return await AppDeployCommand.PreviewCreateAsync(createClient.Apps, createProject, req, dbOverrides, bucketOverrides,
                createOpts.GetValueOrDefault("--key"), createOpts.GetValueOrDefault("--data"), createOpts.ContainsKey("--refresh-data"), json, ct).ConfigureAwait(false);
        }
    }
}
