using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationBacklogWorker
{
    public const string DeletedRetentionVariable = "TS_DELETED_DATABASE_RETENTION_SECONDS";

    private static readonly TimeSpan DefaultDeletedRetention = TimeSpan.FromDays(400);

    private static readonly TimeSpan LongestPrunePause = TimeSpan.FromHours(1);

    private static readonly TimeSpan ShortestPrunePause = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan LeftoverAge = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan OrphanFileAge = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan InitialLeftoverDelay = TimeSpan.FromMinutes(6);

    private static readonly TimeSpan LeftoverInterval = TimeSpan.FromMinutes(5);

    private string? _pruneFailure;

    private string _afterConflict = string.Empty;

    private async ValueTask<bool> RecheckDeleteConflictsAsync(CancellationToken cancellationToken)
    {
        var page = await engine.ListDeleteConflictsAsync(_afterConflict, cancellationToken);
        if (page is not IReadOnlyList<DeleteConflict> conflicts)
        {
            return false;
        }

        _afterConflict = conflicts.Count == 0 ? string.Empty : conflicts[^1].DatabaseKey;
        var changed = false;
        foreach (var conflict in conflicts)
        {
            if (!TieredStorageService.TryParseDatabaseKey(conflict.DatabaseKey, out var projectId, out var database)
                || PlatformIdentity.IsPlatformProject(projectId))
            {
                continue;
            }

            using var lease = await systemStore.AcquireDatabaseLifecycleGateAsync(projectId, database, cancellationToken);
            var result = await engine.RecheckDeleteConflictAsync(conflict, ConfirmAbsentAsync, cancellationToken);
            if (result is DeleteConflictResolved resolved)
            {
                changed = true;
                LogDeleteResolved(logger, conflict.DatabaseKey, resolved.Reason);
            }
            else if (!_named.Contains((SystemStore.SystemDb, $"{DeadLetterReasons.DatabaseNewerOps}:{conflict.DatabaseKey}")))
            {
                LogDeleteRetained(logger, conflict.DatabaseKey, result is DeleteConflictRetained held ? held.Reason : "unreadable");
            }
        }

        return changed;
    }

    private async ValueTask<bool> ConfirmAbsentAsync(string key, CancellationToken cancellationToken) =>
        await tiering.GetLocalColdAsync(key, cancellationToken) is TierNotColdLocal;

    [LoggerMessage(EventId = 7210, Level = LogLevel.Information, Message = "Resolved a conflicting delete of {DatabaseKey} after checking the local replica ({Reason})")]
    private static partial void LogDeleteResolved(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7211, Level = LogLevel.Information, Message = "Kept a conflicting delete of {DatabaseKey} after checking the local replica ({Reason})")]
    private static partial void LogDeleteRetained(ILogger logger, string databaseKey, string reason);

    private async Task RemoveDeletedLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RemoveDeletedAsync(stoppingToken);
                await engine.WaitForPendingDatabaseDeletesAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RemoveDeletedAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await engine.RetryPendingDatabaseDeletesAsync(cancellationToken) is PendingDatabaseDeletesRetried { Attempted: > 0 })
            {
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTickCrashed(logger, exception);
        }
    }

    private async Task PruneDeletedLoopAsync(CancellationToken stoppingToken)
    {
        var retention = ReadDeletedRetention(compaction.DeletedRetention);
        var pause = retention < LongestPrunePause ? retention : LongestPrunePause;
        pause = pause < ShortestPrunePause ? ShortestPrunePause : pause;
        var leftoverPause = pause < LeftoverInterval ? pause : LeftoverInterval;
        try
        {
            await Task.WhenAll(
                DiscardLeftoversLoopAsync(pause, leftoverPause, stoppingToken),
                PruneTombstonesLoopAsync(retention, pause, stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task DiscardLeftoversLoopAsync(TimeSpan pause, TimeSpan leftoverPause, CancellationToken stoppingToken)
    {
        var initialDelay = pause < InitialLeftoverDelay ? pause : InitialLeftoverDelay;
        await Task.Delay(initialDelay, timeProvider, stoppingToken);
        await DiscardLeftoversAsync(stoppingToken);
        using var timer = new PeriodicTimer(leftoverPause, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await DiscardLeftoversAsync(stoppingToken);
        }
    }

    private async Task PruneTombstonesLoopAsync(TimeSpan retention, TimeSpan pause, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(pause, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await PruneDeletedAsync(retention, stoppingToken);
        }
    }

    private async ValueTask DiscardLeftoversAsync(CancellationToken cancellationToken)
    {
        if (!coordinator.HearsEveryPeer())
        {
            return;
        }

        try
        {
            var now = timeProvider.GetUtcNow();
            var candidates = new HashSet<string>(
                await engine.ListDeletedDatabasesStillHereAsync(now - LeftoverAge, cancellationToken),
                StringComparer.Ordinal);
            if (coordinator.CatalogCurrent && coordinator.InitialSyncComplete)
            {
                var orphanCutoff = (now - OrphanFileAge).UtcDateTime;
                foreach (var (databaseKey, lastWriteUtc) in engine.EnumerateDatabaseFiles())
                {
                    if (lastWriteUtc < orphanCutoff && TieredStorageService.TryParseDatabaseKey(databaseKey, out _, out _))
                    {
                        candidates.Add(databaseKey);
                    }
                }
            }

            foreach (var databaseKey in candidates)
            {
                if (TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var database)
                    && !PlatformIdentity.IsPlatformProject(projectId)
                    && await catchUp.FindDatabaseAsync(projectId, database, cancellationToken) is SystemNotFound
                    && await systemStore.DiscardLeftoverAsync(projectId, database, cancellationToken))
                {
                    LogLeftoverDiscarded(logger, databaseKey);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTickCrashed(logger, exception);
        }
    }

    private async ValueTask PruneDeletedAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        try
        {
            var peers = discovery.GetPeers();
            var resolved = coordinator.OpLogHolds.Resolve(
                SystemStore.SystemDb,
                [.. peers.Select(static peer => peer.Node)],
                engine.GetCachedRestoreEpoch(SystemStore.SystemDb),
                compaction.PeerHoldBound);
            if (resolved.Stale.Count > 0)
            {
                return;
            }

            var pruned = await engine.PruneDeletedDatabasesAsync(SystemStore.DatabasesCol, resolved.Holds, timeProvider.GetUtcNow() - retention, cancellationToken);
            switch (pruned)
            {
                case DeletedDatabasesPruned done:
                    _pruneFailure = null;
                    if (done.Databases + done.Records > 0)
                    {
                        LogDeletedPruned(logger, done.Databases, done.Records);
                    }

                    break;
                case StorageFailure failure when !string.Equals(_pruneFailure, failure.Detail, StringComparison.Ordinal):
                    _pruneFailure = failure.Detail;
                    LogPruneFailed(logger, failure.Detail);
                    break;
                case StorageFailure:
                    break;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTickCrashed(logger, exception);
        }
    }

    private static TimeSpan ReadDeletedRetention(TimeSpan peerRetention)
    {
        var configured = long.TryParse(Environment.GetEnvironmentVariable(DeletedRetentionVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : DefaultDeletedRetention;
        return configured > peerRetention ? configured : peerRetention;
    }

    [LoggerMessage(EventId = 7184, Level = LogLevel.Information, Message = "Dropped what the system database still kept of {Databases} deleted database(s) and {Records} record(s), which every peer has seen deleted")]
    private static partial void LogDeletedPruned(ILogger logger, int databases, int records);

    [LoggerMessage(EventId = 7186, Level = LogLevel.Information, Message = "Removed the files of {DatabaseKey}, which was deleted and exists on no server")]
    private static partial void LogLeftoverDiscarded(ILogger logger, string databaseKey);

    [LoggerMessage(EventId = 7185, Level = LogLevel.Warning, Message = "What is left of deleted databases could not be dropped: {Reason}")]
    private static partial void LogPruneFailed(ILogger logger, string reason);
}
