using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class PushReplicationOpsEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    DocumentEngine engine,
    ReplicationConfig config,
    ReplicationWireMetrics metrics,
    ILogger<PushReplicationOpsEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/internal/replication/push");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<ReplicationPushRequest>("application/json");
        Produces<ReplicationPushResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status409Conflict);
        Produces<ReplicationError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ReplicationError>(StatusCodes.Status415UnsupportedMediaType);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerAuthorized => await ReadAndApplyAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAndApplyAsync(CancellationToken cancellationToken)
    {
        var body = await ReplicationCompression.ReadPushRequestAsync(HttpContext.Request, metrics, cancellationToken);
        return body switch
        {
            ReplicationPushRequest request => await ApplyAsync(request, cancellationToken),
            ReplicationBodyInvalid invalid => PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_body", invalid.Reason),
            ReplicationBodyTooLarge tooLarge => PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "body_too_large", $"Decoded push body exceeds {tooLarge.LimitBytes} bytes."),
            ReplicationEncodingUnsupported unsupported => PeerAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_encoding", $"Content-Encoding '{unsupported.Encoding}' is not supported; use identity or zstd."),
        };
    }

    private async ValueTask<IResult> ApplyAsync(ReplicationPushRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SourceNode) || string.Equals(request.SourceNode, config.NodeId, StringComparison.Ordinal))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_source", "Push source node must be a different peer.");
        }

        if (!ReplicationCoordinator.IsReplicableDatabaseKey(request.DatabaseKey))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_database", "Database key is not replicable.");
        }

        if (request.Entries is not { Count: > 0 } entries)
        {
            return await RespondAsync(request.DatabaseKey, new ApplyRemoteBatchResult(0, 0, 0, 0, 0, []), cancellationToken);
        }

        var view = await coordinator.ReadRestoreEpochViewAsync(request.DatabaseKey, cancellationToken);
        return view switch
        {
            RestoreEpochView epochs when request.RestoreEpoch != epochs.LocalApplied || epochs.AwaitingAdoption => RejectEpoch(request, epochs),
            RestoreEpochView => await ApplyMatchingEpochAsync(request, entries, cancellationToken),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private IResult RejectEpoch(ReplicationPushRequest request, RestoreEpochView epochs)
    {
        if (request.RestoreEpoch > epochs.LocalApplied || epochs.AwaitingAdoption)
        {
            coordinator.RequestCatchUp(request.DatabaseKey);
        }

        var code = request.RestoreEpoch < epochs.LocalApplied ? "stale_restore_epoch" : "restore_epoch_mismatch";
        return PeerAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            code,
            $"Push carries restore epoch {request.RestoreEpoch}; local applied epoch is {epochs.LocalApplied} (authoritative {epochs.Authoritative}).");
    }

    private async ValueTask<IResult> ApplyMatchingEpochAsync(ReplicationPushRequest request, IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        var copied = !engine.DatabaseExists(request.DatabaseKey);
        var applied = await coordinator.ApplyIncomingBatchAsync(
            request.DatabaseKey,
            entries,
            request.RestoreEpoch,
            request.SourceNode,
            PeerCursorAdvance.WhenContiguous,
            request.Skipped,
            cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult { DeferredCount: > 0 } stalled => await RespondCopiedAsync(
                request,
                copied ? MaxSeq(entries) : 0,
                Stopped(request, stalled.StallReason ?? "The batch stalled.", stalled),
                cancellationToken),
            ApplyRemoteBatchResult result => await RespondCopiedAsync(request, copied ? MaxSeq(entries) : 0, Progressed(request, result), cancellationToken),
            ApplyRemoteBatchPartial partial => Stopped(request, partial.Failure.Detail, FailCopied(request, copied, partial.Failure)),
            StorageFailure failure => Stopped(request, failure.Detail, FailCopied(request, copied, failure)),
        };
    }

    private T Stopped<T>(ReplicationPushRequest request, string reason, T response)
    {
        if (engine.RecordReplicationStreamStopped(request.DatabaseKey, request.SourceNode, ReplicationStreamDirection.Push))
        {
            LogPushStopped(logger, request.DatabaseKey, request.SourceNode, reason);
        }

        return response;
    }

    private ApplyRemoteBatchResult Progressed(ReplicationPushRequest request, ApplyRemoteBatchResult result)
    {
        if (engine.RecordReplicationStreamProgress(request.DatabaseKey, request.SourceNode, ReplicationStreamDirection.Push))
        {
            LogPushResumed(logger, request.DatabaseKey, request.SourceNode);
        }

        return result;
    }

    private static long MaxSeq(IReadOnlyList<OpLogEntry> entries)
    {
        var max = 0L;
        for (var i = 0; i < entries.Count; i++)
        {
            max = Math.Max(max, entries[i].Seq);
        }

        return max;
    }

    private IResult FailCopied(ReplicationPushRequest request, bool copied, StorageFailure failure)
    {
        if (copied)
        {
            coordinator.NoteBehindSender(request.DatabaseKey, request.SourceNode);
        }

        return PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail);
    }

    private async ValueTask<IResult> RespondCopiedAsync(ReplicationPushRequest request, long copiedThrough, ApplyRemoteBatchResult result, CancellationToken cancellationToken)
    {
        var summary = await engine.GetReplicationSummaryAsync(request.DatabaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => RespondCopied(request.SourceNode, copiedThrough, found, result),
            StorageFailure failure => FailCopied(request, copiedThrough > 0, failure),
        };
    }

    private ReplicationPayloadResult RespondCopied(string sourceNode, long copiedThrough, DatabaseReplicationSummary found, ApplyRemoteBatchResult result)
    {
        if (CursorFor(found, sourceNode) < copiedThrough)
        {
            coordinator.NoteBehindSender(found.DatabaseKey, sourceNode);
        }

        return Respond(found, result);
    }

    private static long CursorFor(DatabaseReplicationSummary summary, string node)
    {
        for (var i = 0; i < summary.PeerCursors.Count; i++)
        {
            if (string.Equals(summary.PeerCursors[i].PeerNode, node, StringComparison.Ordinal))
            {
                return summary.PeerCursors[i].LastSeq;
            }
        }

        return 0;
    }

    private async ValueTask<IResult> RespondAsync(string databaseKey, ApplyRemoteBatchResult result, CancellationToken cancellationToken)
    {
        var summary = await engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => Respond(found, result),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private ReplicationPayloadResult Respond(DatabaseReplicationSummary found, ApplyRemoteBatchResult result)
    {
        coordinator.NoteHeldSummary(found);
        return ReplicationPayloadResult.Create(
            HttpContext,
            new ReplicationPushResponse(
                config.NodeId,
                found.DatabaseKey,
                result.AppliedCount,
                result.DuplicateCount,
                result.SupersededCount,
                result.DeferredCount,
                found.LastSeq,
                found.MaxHlc),
            ReplicationWireKind.Control,
            metrics);
    }

    [LoggerMessage(EventId = 7147, Level = LogLevel.Warning, Message = "Replication push of {DatabaseKey} from {PeerNode} stopped before the cursor moved: {Reason}")]
    private static partial void LogPushStopped(ILogger logger, string databaseKey, string peerNode, string reason);

    [LoggerMessage(EventId = 7148, Level = LogLevel.Information, Message = "Replication push of {DatabaseKey} from {PeerNode} is applying again")]
    private static partial void LogPushResumed(ILogger logger, string databaseKey, string peerNode);
}
