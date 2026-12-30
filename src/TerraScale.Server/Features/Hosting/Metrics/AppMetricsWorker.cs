using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsWorker(
    AppMetricsConfig config,
    AppMetricsStore store,
    AppAlertRuleStore ruleStore,
    AppMetricsCluster cluster,
    AppAlertEvaluator evaluator,
    PeerDiscovery discovery,
    TimeProvider timeProvider,
    ILogger<AppMetricsWorker> logger) : BackgroundService
{
    private long _nextPruneAt;
    private long _nextAlertAt;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await store.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFlushFailed(logger, ex.Message);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        _nextPruneAt = now + (long)config.PruneInterval.TotalSeconds;
        _nextAlertAt = now + (long)config.AlertInterval.TotalSeconds;

        using var timer = new PeriodicTimer(config.FlushInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunTickAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunTickAsync(CancellationToken cancellationToken)
    {
        switch (await store.FlushAsync(cancellationToken).ConfigureAwait(false))
        {
            case AppMetricsFlushed:
                break;
            case AppMetricsStorageFailure failure:
                LogFlushFailed(logger, failure.Message);
                break;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (now >= _nextPruneAt)
        {
            _nextPruneAt = now + (long)config.PruneInterval.TotalSeconds;
            switch (await store.PruneAsync(cancellationToken).ConfigureAwait(false))
            {
                case AppMetricsFlushed:
                    break;
                case AppMetricsStorageFailure failure:
                    LogPruneFailed(logger, failure.Message);
                    break;
            }
        }

        if (now >= _nextAlertAt)
        {
            _nextAlertAt = now + (long)config.AlertInterval.TotalSeconds;
            await EvaluateAlertsAsync(now, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask EvaluateAlertsAsync(long nowEpoch, CancellationToken cancellationToken)
    {
        var enabledRules = await ruleStore.ListEnabledAsync(cancellationToken).ConfigureAwait(false);
        if (enabledRules.Count == 0)
        {
            return;
        }

        var peerNodes = BuildPeerNodes();
        for (var i = 0; i < enabledRules.Count; i++)
        {
            var rule = enabledRules[i];
            if (!rule.Enabled)
            {
                continue;
            }

            var key = new AppKey(rule.ProjectId, rule.App);
            if (!AppAlertOwnership.IsOwner(key.Id, config.Node, peerNodes))
            {
                continue;
            }

            try
            {
                var minutes = Math.Max(1, rule.SustainedMinutes);
                var endEpoch = AppMetricsWindow.Floor(nowEpoch, AppMetricsWindow.MinuteStep) + AppMetricsWindow.MinuteStep;
                var startEpoch = endEpoch - (minutes * AppMetricsWindow.MinuteStep);
                var window = new AppMetricsWindow("alert", AppMetricsWindow.MinuteTable, startEpoch, endEpoch, AppMetricsWindow.MinuteStep);
                var queried = await cluster.ReadWindowAsync(key, window, release: null, askPeers: true, cancellationToken).ConfigureAwait(false);
                if (queried is AppMetricsResponse response)
                {
                    await evaluator.EvaluateAsync(key, response.Totals, rule, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogAlertFailed(logger, key.Name, ex.Message);
            }
        }
    }

    private AppAlertPeerNode[] BuildPeerNodes()
    {
        var peers = discovery.GetPeers();
        if (peers.Count == 0)
        {
            return [];
        }

        var nodes = new AppAlertPeerNode[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            nodes[i] = new AppAlertPeerNode(peer.Node, discovery.IsReachable(peer.Node));
        }

        return nodes;
    }

    [LoggerMessage(EventId = 7480, Level = LogLevel.Warning, Message = "App metrics flush failed: {Detail}")]
    private static partial void LogFlushFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7481, Level = LogLevel.Warning, Message = "App metrics prune failed: {Detail}")]
    private static partial void LogPruneFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7482, Level = LogLevel.Warning, Message = "App alert evaluation failed for {App}: {Detail}")]
    private static partial void LogAlertFailed(ILogger logger, string app, string detail);
}
