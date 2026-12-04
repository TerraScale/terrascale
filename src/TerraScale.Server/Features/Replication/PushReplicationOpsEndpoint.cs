using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class PushReplicationOpsEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    DocumentEngine engine,
    ReplicationConfig config,
    ReplicationWireMetrics metrics) : EndpointWithoutRequest<IResult>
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
        var applied = await coordinator.ApplyIncomingBatchAsync(
            request.DatabaseKey,
            entries,
            request.SourceNode,
            PeerCursorAdvance.WhenContiguous,
            request.Skipped,
            cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult result => await RespondAsync(request.DatabaseKey, result, cancellationToken),
            ApplyRemoteBatchPartial partial => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", partial.Failure.Detail),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private async ValueTask<IResult> RespondAsync(string databaseKey, ApplyRemoteBatchResult result, CancellationToken cancellationToken)
    {
        var summary = await engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => ReplicationPayloadResult.Create(
                HttpContext,
                new ReplicationPushResponse(
                    config.NodeId,
                    databaseKey,
                    result.AppliedCount,
                    result.DuplicateCount,
                    result.SupersededCount,
                    result.DeferredCount,
                    found.LastSeq,
                    found.MaxHlc),
                ReplicationWireKind.Control,
                metrics),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }
}
