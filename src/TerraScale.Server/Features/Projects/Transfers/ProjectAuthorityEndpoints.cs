using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed class ProjectAuthorityCommandEndpoint(
    PeerAuth peerAuth,
    ProjectAuthority authority,
    ProjectAuthorityClient client,
    ProjectCommands commands,
    ReplicationCoordinator coordinator) : Endpoint<ProjectAuthorityCommand, IResult>
{
    public override void Configure()
    {
        Post("/" + ProjectAuthorityClient.CommandPath);
        AuthenticateInHandler();
        Tags("Projects");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<ProjectAuthorityCommand>("application/json");
        Produces<ProjectAuthorityReply>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(ProjectAuthorityCommand request, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Results.Json(await AcceptAsync(request, cancellationToken), ServerJson.Options),
        };

    private async ValueTask<ProjectAuthorityReply> AcceptAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        if (command is not { Kind.Length: > 0, AuthorityNode.Length: > 0, ActorUserId: { } })
        {
            return new ProjectAuthorityReply(StatusCodes.Status400BadRequest, "validation_error", "The project command is incomplete.");
        }

        if (!authority.Accepts(command.AuthorityNode))
        {
            return new ProjectAuthorityReply(StatusCodes.Status503ServiceUnavailable, ProjectAuthority.DisagreementCode,
                "Project changes are paused while the servers disagree on which one decides. Retry the same request in a few seconds.", Retryable: true);
        }

        if (await authority.GuardAsync(client, cancellationToken) is { } refused)
        {
            return ProjectRouter.Unavailable(refused);
        }

        var fromNode = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (fromNode.Length > 0)
        {
            await coordinator.PullSystemFromPeerAsync(fromNode, cancellationToken);
        }

        return await commands.ExecuteAsync(command, cancellationToken);
    }
}

public sealed class ProjectAuthorityNodeEndpoint(PeerAuth peerAuth, ProjectAuthority authority) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/" + ProjectAuthorityClient.AuthorityNodePath);
        AuthenticateInHandler();
        Tags("Projects");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ProjectAuthorityNodeReply>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Results.Json(new ProjectAuthorityNodeReply(authority.Node, authority.Capability.Value, authority.LocalNode), ServerJson.Options),
        });
}

public sealed class OwnershipFenceEndpoint(
    PeerAuth peerAuth,
    ProjectAuthority authority,
    OwnershipFence fence,
    TransferCancelWishes wishes,
    ReplicationCoordinator coordinator) : Endpoint<FenceRequest, IResult>
{
    public override void Configure()
    {
        Post("/" + ProjectAuthorityClient.FencePath);
        AuthenticateInHandler();
        Tags("Projects");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<FenceRequest>("application/json");
        Produces<FenceReply>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(FenceRequest request, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Results.Json(await ProbeAsync(request, cancellationToken), ServerJson.Options),
        };

    private async ValueTask<FenceReply> ProbeAsync(FenceRequest request, CancellationToken cancellationToken)
    {
        if (!authority.Capability.Supported)
        {
            return new FenceReply(false, false, authority.Capability.Value, 0, null);
        }

        var fromNode = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (fromNode.Length > 0)
        {
            await coordinator.PullSystemFromPeerAsync(fromNode, cancellationToken);
        }

        await fence.ReloadAsync(cancellationToken);
        return fence.Probe(request, authority.Capability.Value) with { CancelSaved = wishes.Has(request.TransferId) };
    }
}
