using System.Globalization;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupSchedulerWorker(
    BackupService backups,
    BackupConfig config,
    DocumentEngine engine,
    TimeProvider timeProvider,
    ILogger<BackupSchedulerWorker> logger,
    ServerConfig? serverConfig = null,
    ReplicationCoordinator? coordinator = null,
    PeerDiscovery? discovery = null) : BackgroundService
{
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan StartupDegradedRetryInterval = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan DegradedRetryInterval = TimeSpan.FromMinutes(30);

    public static readonly TimeSpan DegradedRetryWindow = TimeSpan.FromHours(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, timeProvider, stoppingToken);
            if (coordinator is not null)
            {
                await backups.ReconcileRestoreEpochsAsync(coordinator.RequestCatchUp, stoppingToken);
            }

            if (!config.ScheduleEnabled)
            {
                return;
            }

            if (config.HasScheduleWindow)
            {
                await RunWindowedLoopAsync(stoppingToken);
                return;
            }

            LogScheduleEnabled(logger, config.ScheduleInterval.TotalHours, config.RetentionCount, config.RetentionDays);
            var startupSettlePending = true;
            using var timer = new PeriodicTimer(config.ScheduleInterval, timeProvider);
            do
            {
                var tick = await RunTickAsync(startupSettlePending, stoppingToken);
                startupSettlePending = false;
                while (tick is TickResult.UploadsHeld or TickResult.StartupSettleRetry)
                {
                    var retryDelay = tick == TickResult.StartupSettleRetry
                        ? StartupDegradedRetryInterval
                        : DegradedRetryInterval;
                    await Task.Delay(retryDelay, timeProvider, stoppingToken);
                    tick = await RunTickAsync(isStartupSettleCheck: false, stoppingToken);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunWindowedLoopAsync(CancellationToken stoppingToken)
    {
        var dayLabel = config.ScheduleDayOfWeek?.ToString() ?? "Daily";
        var hourUtc = config.ScheduleHourUtc ?? 0;
        var firstNext = BackupConfig.NextScheduledRunUtc(timeProvider.GetUtcNow(), config.ScheduleDayOfWeek, hourUtc);
        LogWindowScheduleEnabled(logger, dayLabel, hourUtc, firstNext, config.RetentionCount, config.RetentionDays);

        var startupSettlePending = true;
        DateTimeOffset? lastScheduledRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = timeProvider.GetUtcNow();
            var anchor = lastScheduledRun is { } previous && previous > now ? previous : now;
            var nextRun = BackupConfig.NextScheduledRunUtc(anchor, config.ScheduleDayOfWeek, hourUtc);
            var previousWindow = nextRun.AddDays(config.ScheduleDayOfWeek.HasValue ? -7 : -1);
            if (lastScheduledRun is null && now < previousWindow + DegradedRetryWindow)
            {
                nextRun = previousWindow;
            }
            var delay = nextRun - now;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, timeProvider, stoppingToken);
            }

            lastScheduledRun = nextRun;
            var windowEnd = nextRun + DegradedRetryWindow;
            var tick = await RunTickAsync(startupSettlePending && delay <= TimeSpan.Zero, stoppingToken);
            startupSettlePending = false;
            while (tick != TickResult.Settled)
            {
                var remaining = windowEnd - timeProvider.GetUtcNow();
                if (tick != TickResult.UploadsHeld && remaining <= TimeSpan.Zero)
                {
                    break;
                }

                var interval = tick == TickResult.StartupSettleRetry
                    ? StartupDegradedRetryInterval
                    : DegradedRetryInterval;
                var retryDelay = tick != TickResult.UploadsHeld && remaining < interval
                    ? remaining
                    : interval;
                await Task.Delay(retryDelay, timeProvider, stoppingToken);
                tick = await RunTickAsync(isStartupSettleCheck: false, stoppingToken);
            }

            if (tick != TickResult.Settled)
            {
                LogWindowIncomplete(logger, nextRun.ToString("O", CultureInfo.InvariantCulture));
            }
        }
    }

    private enum TickResult
    {
        Settled,
        StartupSettleRetry,
        RetryNeeded,
        UploadsHeld,
    }

    private async ValueTask<TickResult> RunTickAsync(bool isStartupSettleCheck, CancellationToken stoppingToken)
    {
        var retryNeeded = false;
        var deferredCount = 0;
        try
        {
            var result = await backups.RunScheduledBackupsAsync(
                target =>
                {
                    var turn = EvaluateTarget(target, out var deferred);
                    if (deferred)
                    {
                        deferredCount++;
                    }

                    return turn;
                },
                async (target, token) =>
                {
                    var ready = await PrepareTargetAsync(target, token);
                    retryNeeded |= ready is null;
                    return ready;
                },
                stoppingToken);
            if (result.UploadsRefused)
            {
                return TickResult.UploadsHeld;
            }

            retryNeeded |= result.Failed > 0;
            if (SweepsDeletedDatabases())
            {
                await backups.PurgeDeletedDatabasesAsync(stoppingToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogTickFailed(logger, ex);
            retryNeeded = true;
        }

        if (deferredCount > 0)
        {
            if (isStartupSettleCheck && !retryNeeded)
            {
                LogRegionDegradedSettleDeferred(logger, deferredCount, serverConfig?.Region ?? "local");
                return TickResult.StartupSettleRetry;
            }

            LogRegionDegradedDeferred(logger, deferredCount, serverConfig?.Region ?? "local");
            return TickResult.RetryNeeded;
        }

        return retryNeeded ? TickResult.RetryNeeded : TickResult.Settled;
    }

    private bool SweepsDeletedDatabases() =>
        !backups.BackupsAreShared
        || discovery is null
        || discovery.GetPeers().All(peer => string.CompareOrdinal(engine.NodeId, peer.Node) < 0);

    private BackupTurn EvaluateTarget(ScheduledBackupTarget target, out bool deferred)
    {
        var ownership = EvaluateOwnership(
            target.Regions,
            engine.NodeId,
            serverConfig?.Region,
            discovery);
        deferred = ownership == TargetOwnership.DeferredRegionDegraded;
        if (ownership != TargetOwnership.Owner)
        {
            return BackupTurn.Skip;
        }

        return coordinator is null || coordinator.HasReadyBackupCopy(SystemStore.ProjectDbKey(target.ProjectId, target.DatabaseName))
            ? BackupTurn.Now
            : BackupTurn.AfterOthers;
    }

    private async ValueTask<ScheduledBackupTarget?> PrepareTargetAsync(ScheduledBackupTarget target, CancellationToken cancellationToken)
    {
        if (coordinator is null)
        {
            return target;
        }

        var copy = await coordinator.PrepareBackupCopyAsync(SystemStore.ProjectDbKey(target.ProjectId, target.DatabaseName), cancellationToken);
        return copy switch
        {
            BackupCopyReady => target,
            BackupCopyNowhere nowhere => target with { Trace = nowhere.Trace },
            BackupCopyUnsettled => null,
        };
    }

    internal enum TargetOwnership
    {
        NotOwner,
        Owner,
        DeferredRegionDegraded,
    }

    internal static TargetOwnership EvaluateOwnership(
        IReadOnlyList<string> targetRegions,
        string selfNode,
        string? selfRegionRaw,
        PeerDiscovery? discovery)
    {
        var selfRegion = DatabaseRegions.NormalizeRegion(selfRegionRaw) ?? "local";
        if (targetRegions.Count > 0 && !DatabaseRegions.AllowsRegion(targetRegions, selfRegion))
        {
            return TargetOwnership.NotOwner;
        }

        if (discovery is null)
        {
            return TargetOwnership.Owner;
        }

        var peers = discovery.GetPeers();
        var configuredInRegion = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [selfRegion] = 1,
        };
        var reachableInRegion = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [selfRegion] = 1,
        };
        var reachableCandidates = new List<(string Node, string Region)> { (selfNode, selfRegion) };

        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (string.Equals(peer.Node, selfNode, StringComparison.Ordinal))
            {
                continue;
            }

            var peerRegion = DatabaseRegions.NormalizeRegion(peer.Region) ?? "local";
            configuredInRegion[peerRegion] = configuredInRegion.GetValueOrDefault(peerRegion) + 1;
            if (!discovery.IsReachable(peer.Node))
            {
                continue;
            }

            if (targetRegions.Count > 0 && !DatabaseRegions.AllowsRegion(targetRegions, peerRegion))
            {
                continue;
            }

            reachableInRegion[peerRegion] = reachableInRegion.GetValueOrDefault(peerRegion) + 1;
            reachableCandidates.Add((peer.Node, peerRegion));
        }

        var hasRedundantRegion = false;
        foreach (var count in reachableInRegion.Values)
        {
            if (count >= 2)
            {
                hasRedundantRegion = true;
                break;
            }
        }

        if (hasRedundantRegion)
        {
            if (reachableInRegion[selfRegion] < 2)
            {
                return TargetOwnership.NotOwner;
            }

            for (var i = 0; i < reachableCandidates.Count; i++)
            {
                var candidate = reachableCandidates[i];
                if (reachableInRegion[candidate.Region] >= 2
                    && string.CompareOrdinal(candidate.Node, selfNode) < 0)
                {
                    return TargetOwnership.NotOwner;
                }
            }

            return TargetOwnership.Owner;
        }

        if (configuredInRegion[selfRegion] >= 2)
        {
            return TargetOwnership.DeferredRegionDegraded;
        }

        for (var i = 0; i < reachableCandidates.Count; i++)
        {
            if (string.CompareOrdinal(reachableCandidates[i].Node, selfNode) < 0)
            {
                return TargetOwnership.NotOwner;
            }
        }

        return TargetOwnership.Owner;
    }

    [LoggerMessage(EventId = 7529, Level = LogLevel.Error, Message = "Scheduled backup window {WindowUtc} ended with incomplete backups")]
    private static partial void LogWindowIncomplete(ILogger logger, string windowUtc);

    [LoggerMessage(EventId = 7525, Level = LogLevel.Information, Message = "Scheduled backups enabled every {IntervalHours}h (keep {RetentionCount}, max {RetentionDays} days)")]
    private static partial void LogScheduleEnabled(ILogger logger, double intervalHours, int retentionCount, int retentionDays);

    [LoggerMessage(EventId = 7526, Level = LogLevel.Information, Message = "Scheduled backups enabled on {DayOfWeek} at {HourUtc:00}:00 UTC (next run {NextRunUtc:O}, keep {RetentionCount}, max {RetentionDays} days)")]
    private static partial void LogWindowScheduleEnabled(ILogger logger, string dayOfWeek, int hourUtc, DateTimeOffset nextRunUtc, int retentionCount, int retentionDays);

    [LoggerMessage(EventId = 7527, Level = LogLevel.Warning, Message = "Scheduled backup tick failed")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7528, Level = LogLevel.Warning, Message = "Scheduled backup deferred for {DeferredCount} database(s): region {Region} has no redundant healthy peer")]
    private static partial void LogRegionDegradedDeferred(ILogger logger, int deferredCount, string region);

    [LoggerMessage(EventId = 7534, Level = LogLevel.Information, Message = "Scheduled backup deferred for {DeferredCount} database(s) in region {Region} while peers settle; retrying shortly")]
    private static partial void LogRegionDegradedSettleDeferred(ILogger logger, int deferredCount, string region);
}
