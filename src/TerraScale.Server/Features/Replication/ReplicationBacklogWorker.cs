using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationBacklogWorker(
    DocumentEngine engine,
    ReplicationCoordinator coordinator,
    PeerDiscovery discovery,
    OpLogCompactionConfig compaction,
    DatabaseCatchUp catchUp,
    SystemStore systemStore,
    TieredStorageService tiering,
    TimeProvider timeProvider,
    ILogger<ReplicationBacklogWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private ReplicationBacklog _reported = ReplicationBacklog.Empty;

    private string? _unreadable;

    private string? _drainFailure;

    private string? _persistFailure;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(TickLoopAsync(stoppingToken), DrainRequestLoopAsync(stoppingToken), RemoveDeletedLoopAsync(stoppingToken), PruneDeletedLoopAsync(stoppingToken));

    private async Task TickLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task DrainRequestLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var databaseKey = await engine.WaitForParkedDrainRequestAsync(stoppingToken);
                await DrainAsync(databaseKey, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask DrainAsync(string databaseKey, CancellationToken cancellationToken)
    {
        try
        {
            ReportDrain(await engine.DrainParkedOpsAsync(databaseKey, cancellationToken), databaseKey);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogDrainCrashed(logger, databaseKey, exception);
        }
    }

    private async ValueTask RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var retried = await engine.RetryPendingDatabaseDeletesAsync(cancellationToken);
            if (retried is PendingDatabaseDeletesRetried pass && pass.Deleted + pass.Resolved + pass.DeadLettered > 0)
            {
                LogPendingDeletesPass(logger, pass.Attempted, pass.Deleted, pass.Resolved, pass.StillPending, pass.DeadLettered);
            }

            await ReconcileMissingBacklogsAsync(cancellationToken);
            ReportDrain(await engine.DrainParkedBacklogAsync(cancellationToken), "all databases with parked ops");
            ReportPersist(await engine.PersistReplicationBacklogAsync(cancellationToken));
            ReportStaleIncarnations(engine.TakeUnreportedStaleIncarnations());
            var backlog = await engine.GetReplicationBacklogAsync(cancellationToken);
            if (backlog is ReplicationBacklog { DeadLetters: > 0 } && await RecheckDeleteConflictsAsync(cancellationToken))
            {
                backlog = await engine.GetReplicationBacklogAsync(cancellationToken);
            }

            switch (backlog)
            {
                case ReplicationBacklog current:
                    await ReportAsync(current, cancellationToken);
                    break;
                case StorageFailure failure when !string.Equals(_unreadable, failure.Detail, StringComparison.Ordinal):
                    _unreadable = failure.Detail;
                    LogBacklogUnreadable(logger, failure.Detail);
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

    private void ReportDrain(DrainParkedOutcome outcome, string scope)
    {
        switch (outcome)
        {
            case ParkedOpsDrained:
                Volatile.Write(ref _drainFailure, null);
                break;
            case StorageFailure failure when !string.Equals(Volatile.Read(ref _drainFailure), failure.Detail, StringComparison.Ordinal):
                Volatile.Write(ref _drainFailure, failure.Detail);
                LogDrainFailed(logger, scope, failure.Detail);
                break;
            case StorageFailure:
                break;
        }
    }

    private void ReportStaleIncarnations(IReadOnlyList<StaleIncarnationSupersedes> counts)
    {
        var start = 0;
        while (start < counts.Count)
        {
            var databaseKey = counts[start].DatabaseKey;
            var end = start;
            var total = 0;
            var collections = new List<string>();
            while (end < counts.Count && string.Equals(counts[end].DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                total += counts[end].Count;
                collections.Add($"{counts[end].Collection}={counts[end].Count}");
                end++;
            }

            LogStaleIncarnations(logger, total, databaseKey, string.Join(", ", collections));
            start = end;
        }
    }

    private void ReportPersist(StorageFailure? failure)
    {
        if (failure is not { } stopped)
        {
            _persistFailure = null;
            return;
        }

        if (!string.Equals(_persistFailure, stopped.Detail, StringComparison.Ordinal))
        {
            _persistFailure = stopped.Detail;
            LogPersistFailed(logger, stopped.Detail);
        }
    }

    private async ValueTask ReconcileMissingBacklogsAsync(CancellationToken cancellationToken)
    {
        var missing = engine.GetMissingBacklogDatabases();
        for (var i = 0; i < missing.Count; i++)
        {
            var databaseKey = missing[i];
            if (!TieredStorageService.TryParseDatabaseKey(databaseKey, out _, out _))
            {
                if (await engine.ForgetMissingBacklogAsync(databaseKey, cancellationToken))
                {
                    LogMissingBacklogCleared(logger, databaseKey, "invalid database key");
                }

                continue;
            }

            var hydrated = await tiering.HydrateDatabaseAsync(databaseKey, cancellationToken);
            var forgetReason = hydrated switch
            {
                TierHydrated => null,
                TierAlreadyHot => null,
                TierNotInColdStore => "not present locally or in cold storage",
                TierTombstoned => "database is tombstoned",
                TierDisabled => "not present locally and cold tiering is disabled",
                TierSnapshotCorrupt => null,
                TierSnapshotStale => null,
                TierStorageFailure => null,
            };
            if (forgetReason is not null && await engine.ForgetMissingBacklogAsync(databaseKey, cancellationToken))
            {
                LogMissingBacklogCleared(logger, databaseKey, forgetReason);
            }
        }
    }

    private async ValueTask ReportAsync(ReplicationBacklog current, CancellationToken cancellationToken)
    {
        _unreadable = null;
        if (current == _reported)
        {
            return;
        }

        _reported = current;
        if (current == ReplicationBacklog.Empty)
        {
            LogBacklogCleared(logger);
            _named.Clear();
            return;
        }

        LogBacklog(
            logger,
            current.Parked,
            current.DeadLetters,
            current.DatabasesWithBacklog,
            current.PendingDatabaseDeletes,
            current.StoppedStreams,
            current.RetryFailure ?? "none",
            current.PendingDeleteFailure ?? "none");

        if (current.Parked > 0)
        {
            await LogParkedDetailsAsync(cancellationToken);
        }

        await ReportGivenUpAsync(current.DeadLetters, cancellationToken);
    }

    private async ValueTask LogParkedDetailsAsync(CancellationToken cancellationToken)
    {
        var logged = 0;
        foreach (var databaseKey in engine.GetParkedBacklogDatabases())
        {
            if (logged >= 5)
            {
                return;
            }

            var listed = await engine.ListDeferredOpsAsync(databaseKey, 5 - logged, cancellationToken);
            if (listed is not IReadOnlyList<DeferredOpInfo> ops)
            {
                continue;
            }

            for (var i = 0; i < ops.Count && logged < 5; i++)
            {
                var op = ops[i];
                LogParkedOpDetail(logger, databaseKey, op.Kind, op.Collection, op.DocId ?? "-", op.Attempts, op.FirstDeferredAt, op.WaitsOn, op.Reason);
                logged++;
            }
        }
    }

    [LoggerMessage(EventId = 7140, Level = LogLevel.Warning, Message = "Replication backlog changed: {Parked} parked op(s) and {DeadLetters} dead letter(s) in {Databases} database(s), {PendingDeletes} pending remote database delete(s), {StoppedStreams} stopped stream(s); retry failure: {RetryFailure}; pending-delete pass failure: {PendingDeleteFailure}")]
    private static partial void LogBacklog(ILogger logger, int parked, int deadLetters, int databases, int pendingDeletes, int stoppedStreams, string retryFailure, string pendingDeleteFailure);

    [LoggerMessage(EventId = 7141, Level = LogLevel.Information, Message = "Replication backlog is empty")]
    private static partial void LogBacklogCleared(ILogger logger);

    [LoggerMessage(EventId = 7142, Level = LogLevel.Warning, Message = "Replication backlog could not be read: {Reason}")]
    private static partial void LogBacklogUnreadable(ILogger logger, string reason);

    [LoggerMessage(EventId = 7143, Level = LogLevel.Information, Message = "Pending remote database deletes: {Attempted} attempted, {Deleted} deleted, {Resolved} resolved without a delete, {StillPending} still pending, {DeadLettered} dead-lettered")]
    private static partial void LogPendingDeletesPass(ILogger logger, int attempted, int deleted, int resolved, int stillPending, int deadLettered);

    [LoggerMessage(EventId = 7144, Level = LogLevel.Error, Message = "Replication backlog worker tick failed")]
    private static partial void LogTickCrashed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7149, Level = LogLevel.Warning, Message = "Parked ops of {Scope} could not be retried: {Reason}")]
    private static partial void LogDrainFailed(ILogger logger, string scope, string reason);

    [LoggerMessage(EventId = 7150, Level = LogLevel.Error, Message = "Retrying parked ops of {DatabaseKey} failed")]
    private static partial void LogDrainCrashed(ILogger logger, string databaseKey, Exception exception);

    [LoggerMessage(EventId = 7152, Level = LogLevel.Warning, Message = "{Count} remote op(s) of {DatabaseKey} were superseded because their collection was dropped before them and no later create was seen here; nodes can disagree on them until ops carry their collection incarnation: {Collections}")]
    private static partial void LogStaleIncarnations(ILogger logger, int count, string databaseKey, string collections);

    [LoggerMessage(EventId = 7151, Level = LogLevel.Warning, Message = "Replication backlog registry could not be saved: {Reason}")]
    private static partial void LogPersistFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7156, Level = LogLevel.Information, Message = "Cleared stale replication backlog entry for {DatabaseKey}: {Reason}")]
    private static partial void LogMissingBacklogCleared(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7157, Level = LogLevel.Warning, Message = "Parked replication op in {DatabaseKey}: kind={Kind}, collection={Collection}, doc={DocId}, retries={Retries}, since={FirstDeferredAt}, wait={WaitKey}, reason={Reason}")]
    private static partial void LogParkedOpDetail(ILogger logger, string databaseKey, string kind, string collection, string docId, int retries, string firstDeferredAt, string waitKey, string reason);
}
