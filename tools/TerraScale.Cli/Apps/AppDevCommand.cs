using System.Diagnostics;
using TerraScale;
using HostingError = TerraScale.Hosting.HostingError;

namespace TerraScale.Cli.Apps;

internal static class AppDevCommand
{
    private const int DefaultPort = 8080;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(50);

    internal static async Task<int> RunAsync(
        string directory,
        string? nameOverride,
        int? portOverride,
        bool watch,
        bool noLogs,
        CancellationToken ct)
    {
        if (AppStatic.Detect(directory) is { } site)
        {
            return await AppStatic.DevAsync(site, nameOverride, portOverride ?? DefaultPort, watch, ct);
        }
        var loaded = await AppProjectLoader.LoadAsync(directory, requireComponent: false, ct).ConfigureAwait(false);
        if (loaded is HostingError loadErr)
        {
            return AppCliOutput.WriteHostingError(loadErr, json: false);
        }

        var project = loaded switch
        {
            LoadedAppProject p => p,
            HostingError => throw new InvalidOperationException(),
        };
        var appName = nameOverride ?? project.Manifest.Name;
        var port = portOverride ?? project.DevConfig.Port ?? DefaultPort;

        var serverResult = await AppLocalServer.EnsureRunningAsync(project.Directory, port, ct).ConfigureAwait(false);
        if (serverResult is HostingError serverErr)
        {
            return AppCliOutput.WriteHostingError(serverErr, json: false);
        }

        await using var session = serverResult switch
        {
            LocalServerSession s => s,
            HostingError => throw new InvalidOperationException(),
        };

        var mode = session.Reused ? "reused" : "started";
        Console.Error.WriteLine(AppAnsi.Dim($"server {mode} at {session.Endpoint} (project {session.ProjectId})", error: true));

        using var client = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = session.Endpoint,
            Token = session.ApiKey,
            MaxAttempts = 1,
        });

        if (session.Endpoint.IsLoopback && project.DevConfig.Collections.Count > 0)
        {
            var setup = await AppDatabaseSetup.EnsureAsync(client, session.ProjectId, project, create: true, json: false, local: true, ct).ConfigureAwait(false);
            if (setup != AppExitCodes.Ok)
            {
                return setup;
            }
        }

        using var compiler = new AppKotlinCompiler(project.Directory);
        using var stopLogs = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var logTask = Task.CompletedTask;
        var logsStarted = false;

        async Task<bool> DeployOnceAsync(DateTimeOffset? savedAt, CancellationToken token)
        {
            var deployRequest = new AppDeployRequest(
                project.Directory,
                appName,
                WasmOverride: null,
                ExpectedVersion: null,
                CreateOnly: false,
                NoBuild: false,
                StreamBuildOutput: false,
                ShowProgress: false,
                Endpoint: session.Endpoint,
                Token: session.ApiKey,
                Development: true,
                Compiler: compiler);
            using var deployment = client.WithRequestOptions(AppDeployCommand.ReleaseOptions);
            var outcome = await AppDeployCommand.ExecuteAsync(deployment.Apps, session.ProjectId, deployRequest, token).ConfigureAwait(false);
            return outcome switch
            {
                AppDeploySummary ok => HandleDeploySuccess(ok, savedAt),
                AppDeployFailure fail => HandleDeployFailure(fail),
            };
        }

        bool HandleDeploySuccess(AppDeploySummary ok, DateTimeOffset? savedAt)
        {
            var t = ok.Timings;
            var saveToLive = savedAt is { } ts
                ? $"  save-to-live {AppCliOutput.FormatDuration(TimeProvider.System.GetUtcNow() - ts)}"
                : "";
            var buildPart = t.BuildMs > 0 ? $"  build {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.BuildMs))}" : "";
            Console.Error.WriteLine(
                $"{AppAnsi.Green("live", error: true)}  {AppAnsi.Bold(ok.App.Name, error: true)} {AppAnsi.Dim(AppCliOutput.ShortVersion(ok.App.Version), error: true)}  " +
                $"{AppAnsi.Cyan(ok.App.Url, error: true)}{AppAnsi.Dim($"{buildPart}  upload {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.UploadMs))}  activate {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.ActivateMs))}  total {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(t.TotalMs))}{saveToLive}", error: true)}");
            if (!noLogs && !logsStarted)
            {
                logsStarted = true;
                logTask = Task.Run(() => TailLogsAsync(client.Apps, session.ProjectId, appName, stopLogs.Token), CancellationToken.None);
            }

            return true;
        }

        bool HandleDeployFailure(AppDeployFailure fail)
        {
            Console.Error.WriteLine($"{AppAnsi.Red(fail.BuildFailed ? "build failed" : "deploy failed", error: true)}: {fail.Message}");
            if (logsStarted)
            {
                Console.Error.WriteLine(AppAnsi.Dim("keeping previous live release; waiting for next save", error: true));
            }
            else
            {
                Console.Error.WriteLine(AppAnsi.Dim("waiting for next save", error: true));
            }

            return false;
        }

        using var watcher = watch ? new AppGlobWatcher(
            project.Directory,
            project.DevConfig.Watch,
            project.ComponentRelativePath,
            project.Manifest.Assets?.Directory,
            project.DevConfig.DevBuild) : null;

        await DeployOnceAsync(savedAt: null, ct).ConfigureAwait(false);
        if (watcher is null)
        {
            Console.Error.WriteLine(AppAnsi.Dim("press Ctrl+C to stop", error: true));
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }

            stopLogs.Cancel();
            await AwaitQuietlyAsync(logTask).ConfigureAwait(false);
            return AppExitCodes.Ok;
        }

        Console.Error.WriteLine(AppAnsi.Dim("watching for changes (Ctrl+C to stop)", error: true));
        var sharedWatchers = new List<(string Bundle, string Folder, AppGlobWatcher Watcher)>();
        try
        {
            foreach (var (bundle, relFolder) in project.DevConfig.SharedAssets)
            {
                string fullFolder;
                try
                {
                    fullFolder = AppProjectLoader.ResolveSafePath(project.Directory, relFolder);
                }
                catch (ArgumentException ex)
                {
                    Console.Error.WriteLine(AppAnsi.Yellow($"shared asset '{bundle}': {ex.Message}", error: true));
                    continue;
                }

                if (!Directory.Exists(fullFolder))
                {
                    Console.Error.WriteLine(AppAnsi.Yellow($"shared asset '{bundle}': directory '{relFolder}' not found", error: true));
                    continue;
                }

                var sw = new AppGlobWatcher(fullFolder, ["**/*"], componentPath: null, assetsDirectory: null, buildCommand: null);
                sharedWatchers.Add((bundle, fullFolder, sw));
                Console.Error.WriteLine(AppAnsi.Dim($"watching shared assets '{bundle}' at {relFolder}", error: true));
            }

            var sharedTasks = sharedWatchers
                .Select(entry => WatchSharedBundleAsync(client.Apps, session.ProjectId, entry.Bundle, entry.Folder, entry.Watcher, ct))
                .ToArray();

            while (!ct.IsCancellationRequested)
            {
                var changedAt = await watcher.WaitForChangeAsync(Debounce, ct).ConfigureAwait(false);
                if (changedAt is null)
                {
                    break;
                }

                Console.Error.WriteLine(AppAnsi.Dim("change detected, rebuilding...", error: true));
                var started = Stopwatch.GetTimestamp();
                await DeployOnceAsync(changedAt, ct).ConfigureAwait(false);
                _ = started;
            }

            await Task.WhenAll(sharedTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var entry in sharedWatchers)
            {
                entry.Watcher.Dispose();
            }

            stopLogs.Cancel();
            await AwaitQuietlyAsync(logTask).ConfigureAwait(false);
        }

        return AppExitCodes.Ok;
    }

    private static async Task WatchSharedBundleAsync(AppsClient apps, string projectId, string bundle, string folder, AppGlobWatcher watcher, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var changedAt = await watcher.WaitForChangeAsync(Debounce, ct).ConfigureAwait(false);
                if (changedAt is null)
                {
                    return;
                }

                Console.Error.WriteLine(AppAnsi.Dim($"shared asset '{bundle}' changed, uploading without Wasm build...", error: true));
                var started = Stopwatch.GetTimestamp();
                var outcome = await apps.DeployAssetBundleAsync(projectId, bundle, folder, new AppDeployOptions(), ct).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(started);
                switch (outcome)
                {
                    case SharedAssetBundleInfo info:
                        Console.Error.WriteLine($"{AppAnsi.Green("assets", error: true)}  {AppAnsi.Bold(info.Name, error: true)} {AppAnsi.Dim(info.ShortVersion, error: true)}  {AppAnsi.Dim($"total {AppCliOutput.FormatDuration(elapsed)}  save-to-live {AppCliOutput.FormatDuration(TimeProvider.System.GetUtcNow() - changedAt.Value)}", error: true)}");
                        break;
                    case ApiFailure failure:
                        Console.Error.WriteLine($"{AppAnsi.Red("assets failed", error: true)}: {failure.Message}");
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task TailLogsAsync(AppsClient apps, string projectId, string appName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var ev in apps.StreamLogsAsync(projectId, appName, new AppLogFilter(), ct).ConfigureAwait(false))
                {
                    switch (ev)
                    {
                        case AppLogItem item:
                            Console.Out.WriteLine(AppLogFormatting.FormatItem(item));
                            break;
                        case AppLogGapEvent gap:
                            Console.Error.WriteLine(AppAnsi.Yellow($"log gap on {gap.Node}: {gap.Missed} entries missed", error: true));
                            break;
                        case AppLogServersEvent servers when servers.UnavailableServers.Count > 0:
                            foreach (var down in servers.UnavailableServers)
                            {
                                Console.Error.WriteLine(AppAnsi.Yellow($"log server unavailable: {down.Node} ({down.Region}): {down.Reason}", error: true));
                            }

                            break;
                        case AppLogServersEvent:
                            break;
                        case ApiFailure failure:
                            Console.Error.WriteLine(AppAnsi.Dim($"log stream interrupted: {failure.Message}", error: true));
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                Console.Error.WriteLine(AppAnsi.Dim($"log stream reconnecting: {ex.Message}", error: true));
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static async Task AwaitQuietlyAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
