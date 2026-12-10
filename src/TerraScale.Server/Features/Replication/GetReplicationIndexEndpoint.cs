using System.Globalization;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class GetReplicationIndexEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    ReplicationWireMetrics metrics) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/replication/index");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ChangeIndexPage>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ReadAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAsync(CancellationToken cancellationToken)
    {
        var peerRegion = coordinator.ResolvePeerRegion(HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString());
        var query = HttpContext.Request.Query;
        var key = query["key"].ToString();
        if (key.Length > 0)
        {
            if (!ReplicationCoordinator.IsReplicableDatabaseKey(key))
            {
                return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_database", "Query parameter 'key' is not a replicable database key.");
            }

            var answer = await coordinator.AnswerHoldsAsync(key, cancellationToken, peerRegion);
            return answer switch
            {
                ChangeIndexPage row => ReplicationPayloadResult.Create(HttpContext, row, ReplicationWireKind.Control, metrics),
                ChangeIndexKeyUnknown unknown => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "holding_unknown", $"This node cannot tell yet whether it holds the database: {unknown.Detail}"),
            };
        }

        var sinceRaw = query["since"].ToString();
        long since = 0;
        if (sinceRaw.Length > 0 && (!long.TryParse(sinceRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out since) || since < 0))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_since", "Query parameter 'since' must be a non-negative integer.");
        }

        var limitRaw = query["limit"].ToString();
        var limit = ReplicationCoordinator.MaxIndexPage;
        if (limitRaw.Length > 0 && (!int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > ReplicationCoordinator.MaxIndexPage))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_limit", $"Query parameter 'limit' must be between 1 and {ReplicationCoordinator.MaxIndexPage}.");
        }

        var page = await coordinator.ReadChangeIndexPageAsync(since, limit, cancellationToken, peerRegion);
        return page switch
        {
            ChangeIndexPage found => ReplicationPayloadResult.Create(HttpContext, found, ReplicationWireKind.Control, metrics),
            ChangeIndexFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }
}
