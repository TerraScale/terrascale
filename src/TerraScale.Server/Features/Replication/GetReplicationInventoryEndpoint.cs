using System.Globalization;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class GetReplicationInventoryEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    ReplicationWireMetrics metrics) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/replication/inventory");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ReplicationInventoryResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerAuthorized => await InventoryAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> InventoryAsync(CancellationToken cancellationToken)
    {
        var query = HttpContext.Request.Query;
        var key = query["key"].ToString();
        if (key.Length > 0 && !ReplicationCoordinator.IsReplicableDatabaseKey(key))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_database", "Query parameter 'key' is not a replicable database key.");
        }

        var sinceRaw = query["since"].ToString();
        long since = 0;
        if (sinceRaw.Length > 0 && (!long.TryParse(sinceRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out since) || since < 0))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_since", "Query parameter 'since' must be a non-negative integer.");
        }

        var limitRaw = query["limit"].ToString();
        var limit = ReplicationCoordinator.MaxInventoryPage;
        if (limitRaw.Length > 0 && (!int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > ReplicationCoordinator.MaxInventoryPage))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_limit", $"Query parameter 'limit' must be between 1 and {ReplicationCoordinator.MaxInventoryPage}.");
        }

        var after = query["after"].ToString();
        var request = key.Length > 0
            ? InventoryQuery.ForKey(key)
            : InventoryQuery.Page(since, after.Length > 0 ? after : null, limit);
        var inventory = await coordinator.GetInventoryAsync(request, cancellationToken);
        return inventory switch
        {
            ReplicationInventoryResponse response => ReplicationPayloadResult.Create(HttpContext, response, ReplicationWireKind.Control, metrics),
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }
}
