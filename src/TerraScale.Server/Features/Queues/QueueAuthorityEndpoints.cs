using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

internal static class QueuePeerGate
{
    public static IResult? Check(HttpContext context, PeerAuth peerAuth, PeerDiscovery discovery)
    {
        var auth = peerAuth.Verify(context);
        if (auth is PeerUnauthorized denied) { return PeerAuth.UnauthorizedResult(denied); }
        if (auth is PeerRefused refused) { return PeerAuth.RefusedResult(refused); }
        var node = context.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (node.Length == 0 || discovery.Find(node) is null)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status403Forbidden, PeerAuth.NotAPeerCode, "Request must name a configured peer.");
        }
        return null;
    }
}

public sealed class QueuePingEndpoint(PeerAuth peerAuth, PeerDiscovery discovery) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/queues/ping");
        AuthenticateInHandler();
        Tags("Queues");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(QueuePeerGate.Check(HttpContext, peerAuth, discovery) ?? Results.Ok(new { ok = true }));
}

public sealed class QueueKnownEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, QueueAuthority authority) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/queues/known");
        AuthenticateInHandler();
        Tags("Queues");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (QueuePeerGate.Check(HttpContext, peerAuth, discovery) is { } denied) { return ValueTask.FromResult(denied); }
        var key = HttpContext.Request.Query["key"].ToString();
        return ValueTask.FromResult(Results.Json(authority.GetKnownOwner(key), ServerJson.Options));
    }
}

public sealed class QueueHasSeqEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, ReplicationCoordinator replication) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/queues/has-seq");
        AuthenticateInHandler();
        Tags("Queues");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (QueuePeerGate.Check(HttpContext, peerAuth, discovery) is { } denied) { return denied; }
        var q = HttpContext.Request.Query;
        var projectId = q["projectId"].ToString();
        var database = q["database"].ToString();
        var originNode = q["originNode"].ToString();
        if (projectId.Length == 0 || database.Length == 0 || originNode.Length == 0
            || !long.TryParse(q["minSeq"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minSeq)
            || !long.TryParse(q["restoreEpoch"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var restoreEpoch))
        {
            return Results.Json(new QueueHasSeqResponse(false), ServerJson.Options);
        }
        var engineKey = SystemStore.ResolveEngineKey(projectId, database);
        var hasSeq = await replication.HasQueueSeqAsync(engineKey, originNode, minSeq, restoreEpoch, cancellationToken).ConfigureAwait(false);
        return Results.Json(new QueueHasSeqResponse(hasSeq), ServerJson.Options);
    }
}

public sealed class QueueRefreshEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, QueueAuthority authority) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/internal/queues/refresh");
        AuthenticateInHandler();
        Tags("Queues");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (QueuePeerGate.Check(HttpContext, peerAuth, discovery) is { } denied) { return ValueTask.FromResult(denied); }
        var key = HttpContext.Request.Query["key"].ToString();
        authority.TriggerRefresh(key);
        return ValueTask.FromResult(Results.Ok(new { ok = true }));
    }
}

public sealed class QueueOwnerMoveEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    AuditStore auditStore,
    QueueAuthority authority) : Endpoint<QueueOwnerMoveRequest, IResult>
{
    public override void Configure()
    {
        Post("/platform/queue-owners/move");
        AuthenticateInHandler();
        Tags("Queues");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(QueueOwnerMoveRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken).ConfigureAwait(false);
        if (caller is not AuthenticatedUser user || !await systemStore.IsVerifiedPlatformOwnerAsync(user.UserId, cancellationToken).ConfigureAwait(false))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "Only the platform owner can move queue owners.");
        }

        var (status, body) = await authority.OperatorMoveAsync(HttpContext, auditStore, request, cancellationToken).ConfigureAwait(false);
        return Results.Json(body, ServerJson.Options, statusCode: status);
    }
}
