using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed class PushReplicationOpsEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    DocumentEngine engine,
    ReplicationConfig config) : Endpoint<ReplicationPushRequest, IResult>
{
    public override void Configure()
    {
        Post("/internal/replication/push");
        AuthenticateInHandler();
        Tags("Replication");
        Produces<ReplicationPushResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(ReplicationPushRequest request, CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerAuthorized => await ApplyAsync(request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ApplyAsync(ReplicationPushRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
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

        var applied = await coordinator.ApplyIncomingBatchAsync(request.DatabaseKey, entries, request.SourceNode, cancellationToken);
        return applied switch
        {
            ApplyRemoteBatchResult result => await RespondAsync(request.DatabaseKey, result, cancellationToken),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private async ValueTask<IResult> RespondAsync(string databaseKey, ApplyRemoteBatchResult result, CancellationToken cancellationToken)
    {
        var summary = await engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => Results.Json(
                new ReplicationPushResponse(
                    config.NodeId,
                    databaseKey,
                    result.AppliedCount,
                    result.DuplicateCount,
                    result.SupersededCount,
                    result.DeferredCount,
                    found.LastSeq,
                    found.MaxHlc),
                ReplicationJsonContext.Default.ReplicationPushResponse),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }
}
