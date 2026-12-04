using Microsoft.AspNetCore.Routing;
using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class PullReplicationOpsEndpoint(
    PeerAuth peerAuth,
    DocumentEngine engine,
    ReplicationCoordinator coordinator,
    ReplicationConfig config,
    ReplicationWireMetrics metrics) : EndpointWithoutRequest<IResult>
{
    private const int MaxLimit = 1000;

    public override void Configure()
    {
        Get("/internal/replication/pull");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ReplicationPullResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerAuthorized => await PullAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> PullAsync(CancellationToken cancellationToken)
    {
        var query = HttpContext.Request.Query;
        var databaseKey = query["db"].ToString();
        if (!ReplicationCoordinator.IsReplicableDatabaseKey(databaseKey))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_database", "Query parameter 'db' is not a replicable database key.");
        }

        var sinceRaw = query["since"].ToString();
        long since = 0;
        if (sinceRaw.Length > 0 && (!long.TryParse(sinceRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out since) || since < 0))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_since", "Query parameter 'since' must be a non-negative integer.");
        }

        var limitRaw = query["limit"].ToString();
        var limit = config.PullBatchSize;
        if (limitRaw.Length > 0 && (!int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MaxLimit))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_limit", $"Query parameter 'limit' must be between 1 and {MaxLimit}.");
        }

        var readiness = await ColdOriginGuard.EnsureServableAsync(engine, coordinator, databaseKey, cancellationToken);
        switch (readiness)
        {
            case OriginMissing:
                return Respond(new ReplicationPullResponse(config.NodeId, databaseKey, 0, 0, false, []) { OriginMaxHlc = 0, Exists = false });
            case OriginColdUnavailable cold:
                return ColdOriginGuard.ColdResult(HttpContext, cold);
            case OriginHot:
                break;
        }

        var read = await engine.ReadOpLogSinceAsync(databaseKey, since, limit, cancellationToken);
        return read switch
        {
            IReadOnlyList<OpLogEntry> entries => await RespondAsync(databaseKey, entries, cancellationToken),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private async ValueTask<IResult> RespondAsync(string databaseKey, IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        var summary = await engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        var ownMax = await engine.GetOriginMaxHlcAsync(databaseKey, config.NodeId, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary found => ownMax switch
            {
                long originMax => Respond(new ReplicationPullResponse(
                    config.NodeId,
                    databaseKey,
                    found.LastSeq,
                    found.MaxHlc,
                    entries.Count > 0 && entries[^1].Seq < found.LastSeq,
                    entries)
                {
                    OriginMaxHlc = originMax,
                    RestoreEpoch = found.RestoreEpoch,
                    Exists = true,
                }),
                StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
            },
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }

    private ReplicationPayloadResult Respond(ReplicationPullResponse response) =>
        ReplicationPayloadResult.Create(HttpContext, response, ReplicationWireKind.Pull, metrics);
}
