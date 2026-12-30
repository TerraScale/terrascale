using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public abstract class StrongPeerEndpoint<TRequest>(PeerAuth peerAuth, PeerDiscovery discovery, string route) : EndpointWithoutRequest<IResult>
    where TRequest : class
{
    public override void Configure()
    {
        Post($"/internal/strong/{route}");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (QueuePeerGate.Check(HttpContext, peerAuth, discovery) is { } denied)
        {
            return denied;
        }

        TRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<TRequest>(HttpContext.Request.Body, ServerJson.Options, cancellationToken);
        }
        catch (JsonException)
        {
            request = null;
        }

        return request is null
            ? PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_body", "The request body is not valid.")
            : Results.Json(await AnswerAsync(request, cancellationToken), ServerJson.Options);
    }

    private protected abstract ValueTask<StrongPeerAnswer> AnswerAsync(TRequest request, CancellationToken cancellationToken);
}

public sealed class StrongAppendEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongAppendRequest>(peerAuth, discovery, "append")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongAppendRequest request, CancellationToken cancellationToken) =>
        authority.AcceptAppendAsync(request);
}

public sealed class StrongRenewEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongRenewRequest>(peerAuth, discovery, "renew")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongRenewRequest request, CancellationToken cancellationToken) =>
        authority.AcceptRenewAsync(request);
}

public sealed class StrongSyncEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongSyncRequest>(peerAuth, discovery, "sync")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongSyncRequest request, CancellationToken cancellationToken) =>
        authority.AcceptSyncAsync(request, cancellationToken);
}

public sealed class StrongLogsEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongLogLivesRequest>(peerAuth, discovery, "logs")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongLogLivesRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authority.AcceptLogs(request));
}

public sealed class StrongTakeOverEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongTakeOverRequest>(peerAuth, discovery, "take-over")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongTakeOverRequest request, CancellationToken cancellationToken) =>
        authority.AcceptTakeOverAsync(request, CancellationToken.None);
}

public sealed class StrongMoveEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongMoveRequest>(peerAuth, discovery, "move")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongMoveRequest request, CancellationToken cancellationToken) =>
        authority.Find(request.Key) is { } state
            ? authority.MoveAsync(state, request.ToNode, cancellationToken)
            : ValueTask.FromResult(new StrongPeerAnswer(false, "This server does not serve the database."));
}

public sealed class StrongLookEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongChangeRequest>(peerAuth, discovery, "look")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongChangeRequest request, CancellationToken cancellationToken) =>
        authority.AcceptLookAsync(request, cancellationToken);
}

public sealed class StrongPauseEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongChangeRequest>(peerAuth, discovery, "pause")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongChangeRequest request, CancellationToken cancellationToken) =>
        authority.AcceptPauseAsync(request, cancellationToken);
}

public sealed class StrongLevelEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongChangeRequest>(peerAuth, discovery, "level")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongChangeRequest request, CancellationToken cancellationToken) =>
        authority.AcceptLevelAsync(request, cancellationToken);
}

public sealed class StrongFinishEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority)
    : StrongPeerEndpoint<StrongChangeRequest>(peerAuth, discovery, "finish")
{
    private protected override ValueTask<StrongPeerAnswer> AnswerAsync(StrongChangeRequest request, CancellationToken cancellationToken) =>
        authority.AcceptFinishAsync(request, cancellationToken);
}

public sealed class StrongPingEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/strong/ping");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(QueuePeerGate.Check(HttpContext, peerAuth, discovery, out var node)
            ?? Results.Json(new StrongPing(authority.Incarnation, authority.AcceptsRoles, authority.CountWaitingFor(node)), ServerJson.Options));
}

public sealed class StrongKnownEndpoint(PeerAuth peerAuth, PeerDiscovery discovery, StrongAuthority authority) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/strong/known");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (QueuePeerGate.Check(HttpContext, peerAuth, discovery) is { } denied)
        {
            return denied;
        }

        var key = HttpContext.Request.Query["key"].ToString();
        return Results.Json(
            authority.Find(key) is { } state ? await authority.KnownHereAsync(state) : new StrongKnown(null, null),
            ServerJson.Options);
    }
}

public sealed class StrongOwnerMoveEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    AuditStore auditStore,
    StrongAuthority authority) : Endpoint<StrongOwnerMoveRequest, IResult>
{
    public override void Configure()
    {
        Post("/platform/strong-owners/move");
        AuthenticateInHandler();
        Tags("Databases");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(StrongOwnerMoveRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        if (caller is not AuthenticatedUser user || !await systemStore.IsVerifiedPlatformOwnerAsync(user.UserId, cancellationToken))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "Only the platform owner can move database owners.");
        }

        if (await systemStore.GetDatabaseByNameAsync(request.ProjectId, request.Database, cancellationToken) is not DatabaseInfo { IsStrong: true } database)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", "No strongly consistent database has this name.");
        }

        var (status, answer) = await authority.OperatorMoveAsync(database, request.ToNode, cancellationToken);
        await auditStore.RecordAsync(
            HttpContext, database.ProjectId, "database.strong_owner_move", "database", database.Id,
            AuditStore.Details(("database", database.Name), ("to_node", request.ToNode), ("ok", answer.Ok ? "true" : "false"), ("detail", answer.Reason)));
        return answer is { Ok: true, Entry: { } entry }
            ? Results.Json(new StrongOwnerView(database.ProjectId, database.Name, entry.Owner, entry.Backup, entry.Term), ServerJson.Options)
            : RequestAuth.ErrorResult(status, "strong_owner_not_moved", answer.Reason);
    }
}

public static class StrongConsistencyServiceCollectionExtensions
{
    public static IServiceCollection AddTerraScaleStrongConsistency(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<StrongAuthority>();
        services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<StrongAuthority>());
        services.AddHostedService(static sp => sp.GetRequiredService<StrongAuthority>());
        return services;
    }
}
