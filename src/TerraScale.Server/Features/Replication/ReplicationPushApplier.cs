using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PushApplyError(int StatusCode, string Code, string Message);

public readonly union PushApplyOutcome(ReplicationPushResponse, PushApplyError);

internal static partial class ReplicationPushApplier
{
    private static readonly TimeSpan PullWithinPush = TimeSpan.FromMilliseconds(200);

    public static async ValueTask<PushApplyOutcome> ApplyItemAsync(
        ReplicationCoordinator coordinator,
        DocumentEngine engine,
        ReplicationConfig config,
        ILogger logger,
        string sourceNode,
        string? sourceLayout,
        string databaseKey,
        IReadOnlyList<OpLogEntry>? entries,
        IReadOnlyList<OpLogSkip>? skipped,
        long restoreEpoch,
        CancellationToken cancellationToken)
    {
        if (!ReplicationCoordinator.IsReplicableDatabaseKey(databaseKey))
        {
            return new PushApplyError(StatusCodes.Status400BadRequest, "invalid_database", "Database key is not replicable.");
        }

        if (!PlatformReplication.AdmitsLayout(sourceLayout, databaseKey))
        {
            return new PushApplyError(
                StatusCodes.Status409Conflict,
                PlatformReplication.LayoutMismatchCode,
                PlatformReplication.MismatchMessage(databaseKey, sourceLayout));
        }

        if (await coordinator.IsRegionExplicitlyExcludedAsync(databaseKey, config.Region, cancellationToken))
        {
            return new PushApplyError(
                StatusCodes.Status409Conflict,
                DatabaseRegions.ExcludedCode,
                $"Database '{databaseKey}' is not replicated to region '{config.Region}'.");
        }

        if (coordinator.RefusePush(databaseKey, sourceNode, MaxSeq(entries)))
        {
            return new PushApplyError(
                StatusCodes.Status409Conflict,
                PushReplicationOpsEndpoint.NotHeldCode,
                $"This node does not hold {databaseKey} yet; it is fetching it from its peers.");
        }

        if (entries is not { Count: > 0 } nonEmpty)
        {
            return await BuildResponseAsync(coordinator, engine, config, databaseKey, new ApplyRemoteBatchResult(0, 0, 0, 0, 0, []), cancellationToken);
        }

        var view = await coordinator.ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        return view switch
        {
            RestoreEpochView epochs when restoreEpoch != epochs.LocalApplied || epochs.AwaitingAdoption => RejectEpoch(coordinator, databaseKey, restoreEpoch, epochs),
            RestoreEpochView => await ApplyMatchingEpochAsync(coordinator, engine, config, logger, sourceNode, databaseKey, nonEmpty, skipped, restoreEpoch, cancellationToken),
            StorageFailure failure => new PushApplyError(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private static PushApplyError RejectEpoch(
        ReplicationCoordinator coordinator,
        string databaseKey,
        long restoreEpoch,
        RestoreEpochView epochs)
    {
        if (restoreEpoch > epochs.LocalApplied || epochs.AwaitingAdoption)
        {
            coordinator.RequestCatchUp(databaseKey);
        }

        var code = restoreEpoch < epochs.LocalApplied ? "stale_restore_epoch" : RestoreEpochGuard.MismatchCode;
        return new PushApplyError(
            StatusCodes.Status409Conflict,
            code,
            $"Push carries restore epoch {restoreEpoch}; local applied epoch is {epochs.LocalApplied} (authoritative {epochs.Authoritative}).");
    }

    private static async ValueTask<PushApplyOutcome> ApplyMatchingEpochAsync(
        ReplicationCoordinator coordinator,
        DocumentEngine engine,
        ReplicationConfig config,
        ILogger logger,
        string sourceNode,
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        IReadOnlyList<OpLogSkip>? skipped,
        long restoreEpoch,
        CancellationToken cancellationToken)
    {
        if (await engine.KeepsOwnerOrderAsync(databaseKey, cancellationToken)
            && !await FollowsCursorAsync(engine, databaseKey, sourceNode, entries, cancellationToken)
            && !(skipped is { Count: > 0 } && await engine.FollowsPeerCursorAsync(databaseKey, sourceNode, entries, skipped, cancellationToken)))
        {
            return await PullInOrderAsync(coordinator, engine, config, databaseKey, sourceNode, MaxSeq(entries), restoreEpoch, cancellationToken);
        }

        var applied = await coordinator.ApplyIncomingBatchAsync(
            databaseKey,
            entries,
            restoreEpoch,
            sourceNode,
            PeerCursorAdvance.WhenContiguous,
            skipped,
            cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult { DeferredCount: > 0 } stalled => await BuildResponseAsync(
                coordinator,
                engine,
                config,
                databaseKey,
                Stopped(engine, logger, databaseKey, sourceNode, stalled.StallReason ?? "The batch stalled.", stalled),
                cancellationToken),
            ApplyRemoteBatchResult result => await BuildResponseAsync(
                coordinator,
                engine,
                config,
                databaseKey,
                Progressed(engine, logger, databaseKey, sourceNode, result),
                cancellationToken),
            ApplyRemoteBatchPartial partial => Stopped(
                engine,
                logger,
                databaseKey,
                sourceNode,
                partial.Failure.Detail,
                new PushApplyError(StatusCodes.Status500InternalServerError, "storage_error", partial.Failure.Detail)),
            StorageFailure failure => Stopped(
                engine,
                logger,
                databaseKey,
                sourceNode,
                failure.Detail,
                new PushApplyError(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail)),
        };
    }

    private static async ValueTask<bool> FollowsCursorAsync(
        DocumentEngine engine, string databaseKey, string sourceNode, IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        if (await engine.GetPeerCursorAsync(databaseKey, sourceNode, cancellationToken) is not long cursor || entries[0].Seq > cursor + 1)
        {
            return false;
        }

        for (var i = 1; i < entries.Count; i++)
        {
            if (entries[i].Seq != entries[i - 1].Seq + 1)
            {
                return false;
            }
        }

        return true;
    }

    private static async ValueTask<PushApplyOutcome> PullInOrderAsync(
        ReplicationCoordinator coordinator,
        DocumentEngine engine,
        ReplicationConfig config,
        string databaseKey,
        string sourceNode,
        long throughSeq,
        long restoreEpoch,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PullWithinPush);
        var caughtUp = false;
        try
        {
            caughtUp = await coordinator.SyncQueueFromPeerAsync(sourceNode, databaseKey, throughSeq, restoreEpoch, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            caughtUp = false;
        }

        if (!caughtUp)
        {
            coordinator.RequestCatchUp(databaseKey);
        }

        return await BuildResponseAsync(coordinator, engine, config, databaseKey, new ApplyRemoteBatchResult(0, 0, 0, 0, 0, []), cancellationToken);
    }

    private static async ValueTask<PushApplyOutcome> BuildResponseAsync(
        ReplicationCoordinator coordinator,
        DocumentEngine engine,
        ReplicationConfig config,
        string databaseKey,
        ApplyRemoteBatchResult result,
        CancellationToken cancellationToken)
    {
        if (coordinator.TryGetPushSummary(databaseKey, result, out var lastSeq, out var maxHlc))
        {
            return new ReplicationPushResponse(
                config.NodeId,
                databaseKey,
                result.AppliedCount,
                result.DuplicateCount,
                result.SupersededCount,
                result.DeferredCount,
                lastSeq,
                maxHlc);
        }

        var readAt = coordinator.IndexChanges;
        var summary = await engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => ToResponse(coordinator, config, found, readAt, result),
            StorageFailure failure => new PushApplyError(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private static ReplicationPushResponse ToResponse(
        ReplicationCoordinator coordinator,
        ReplicationConfig config,
        DatabaseReplicationSummary found,
        long readAt,
        ApplyRemoteBatchResult result)
    {
        coordinator.NoteHeldSummary(found, readAt);
        return new ReplicationPushResponse(
            config.NodeId,
            found.DatabaseKey,
            result.AppliedCount,
            result.DuplicateCount,
            result.SupersededCount,
            result.DeferredCount,
            found.LastSeq,
            found.MaxHlc);
    }

    private static T Stopped<T>(DocumentEngine engine, ILogger logger, string databaseKey, string sourceNode, string reason, T response)
    {
        if (engine.RecordReplicationStreamStopped(databaseKey, sourceNode, ReplicationStreamDirection.Push))
        {
            LogPushStopped(logger, databaseKey, sourceNode, reason);
        }

        return response;
    }

    private static ApplyRemoteBatchResult Progressed(DocumentEngine engine, ILogger logger, string databaseKey, string sourceNode, ApplyRemoteBatchResult result)
    {
        if (engine.RecordReplicationStreamProgress(databaseKey, sourceNode, ReplicationStreamDirection.Push))
        {
            LogPushResumed(logger, databaseKey, sourceNode);
        }

        return result;
    }

    private static long MaxSeq(IReadOnlyList<OpLogEntry>? entries)
    {
        var max = 0L;
        if (entries is null)
        {
            return max;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is { } entry)
            {
                max = Math.Max(max, entry.Seq);
            }
        }

        return max;
    }

    [LoggerMessage(EventId = 7147, Level = LogLevel.Warning, Message = "Replication push of {DatabaseKey} from {PeerNode} stopped before the cursor moved: {Reason}")]
    private static partial void LogPushStopped(ILogger logger, string databaseKey, string peerNode, string reason);

    [LoggerMessage(EventId = 7148, Level = LogLevel.Information, Message = "Replication push of {DatabaseKey} from {PeerNode} is applying again")]
    private static partial void LogPushResumed(ILogger logger, string databaseKey, string peerNode);
}
