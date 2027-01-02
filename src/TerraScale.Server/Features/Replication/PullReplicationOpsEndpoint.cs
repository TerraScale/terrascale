using Microsoft.AspNetCore.Routing;
using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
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
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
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

        if (!PlatformReplication.AdmitsRequester(HttpContext, databaseKey))
        {
            return PlatformReplication.MismatchResult(databaseKey, PlatformReplication.RequesterLayout(HttpContext));
        }

        var peerRegion = coordinator.ResolvePeerRegion(HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString());
        if (peerRegion is not null && !await coordinator.IsRegionAllowedForPeerAsync(databaseKey, peerRegion, cancellationToken))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status403Forbidden, DatabaseRegions.ExcludedCode, $"Database '{databaseKey}' is not replicated to region '{peerRegion}'.");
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

        if (await RestoreEpochGuard.RefuseUnadoptedExportAsync(coordinator, databaseKey, cancellationToken) is { } unadopted)
        {
            return unadopted;
        }

        var pulled = await engine.PullOpLogBatchAsync(databaseKey, since, limit, ReplicationCompression.PullPagePayloadBytes(engine.MaxDocumentBytes), cancellationToken);
        if (pulled is OpLogBatch served)
        {
            coordinator.NotePeerPulled(databaseKey, HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString(), since, served.RestoreEpoch);
        }

        return pulled switch
        {
            OpLogBatch batch => Respond(new ReplicationPullResponse(
                config.NodeId,
                databaseKey,
                batch.LastSeq,
                batch.MaxHlc,
                batch.HasMore,
                batch.Entries)
            {
                OriginMaxHlc = batch.OriginMaxHlc,
                RestoreEpoch = batch.RestoreEpoch,
                Exists = true,
                SystemSeq = coordinator.SystemSeq,
                CompactedThrough = batch.CompactedThrough,
                QueueCompactedThrough = batch.QueueCompactedThrough,
            }),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status409Conflict, "database_unavailable", failure.Detail),
        };
    }

    private ReplicationPayloadResult Respond(ReplicationPullResponse response) =>
        ReplicationPayloadResult.Create(HttpContext, response, ReplicationWireKind.Pull, metrics);
}
