using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed class TenantAuthorityEndpoint(
    PeerAuth peerAuth,
    TenantAuthority authority,
    TenantCatalog catalog,
    TenantAuthorityDatabases databases,
    TenantSchemaPublisher publisher,
    SystemStore systemStore,
    ReplicationCoordinator coordinator) : Endpoint<TenantAuthorityCommand, IResult>
{
    public override void Configure()
    {
        Post("/" + TenantAuthorityClient.CommandPath);
        AuthenticateInHandler();
        Tags("Tenancy");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<TenantAuthorityCommand>("application/json");
        Produces<TenantAuthorityReply>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(TenantAuthorityCommand request, CancellationToken cancellationToken)
    {
        var verified = peerAuth.Verify(HttpContext);
        return verified switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => Results.Json(await AcceptAsync(request, cancellationToken), ServerJson.Options),
        };
    }

    private async ValueTask<TenantAuthorityReply> AcceptAsync(TenantAuthorityCommand command, CancellationToken cancellationToken)
    {
        var fromNode = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (command is not { ProjectId: { Length: > 0 }, AuthorityNode: { Length: > 0 }, PreferredRegion: { }, Actor: { } })
        {
            return new TenantAuthorityReply(TenantAuthorityStatuses.Invalid, "The tenancy command is incomplete.");
        }

        if (!authority.Accepts(command.AuthorityNode))
        {
            return TenantAuthorityReplies.Unavailable(authority.Mismatch(command.AuthorityNode, fromNode));
        }

        var project = await LoadProjectAsync(command.ProjectId, fromNode, cancellationToken);
        return project switch
        {
            ProjectInfo found => await DispatchAsync(found, command, cancellationToken),
            SystemNotFound => TenantAuthorityReplies.Unavailable(TenantAuthority.Syncing()),
            SystemStorageError error => TenantAuthorityReplies.Storage(error),
        };
    }

    private async ValueTask<ProjectLookupOutcome> LoadProjectAsync(string projectId, string fromNode, CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        if (lookup is SystemNotFound && fromNode.Length > 0 && await coordinator.PullSystemFromPeerAsync(fromNode, cancellationToken))
        {
            return await systemStore.GetProjectAsync(projectId, cancellationToken);
        }

        return lookup;
    }

    private async ValueTask<TenantAuthorityReply> DispatchAsync(ProjectInfo project, TenantAuthorityCommand command, CancellationToken cancellationToken) =>
        command switch
        {
            { Kind: TenantAuthorityKinds.Schema, Schema: { } schema } =>
                await publisher.PublishLocalAsync(project, schema, command.Actor, cancellationToken),
            { Kind: TenantAuthorityKinds.Settings, Settings: { } settings } => TenantAuthorityReplies.From(
                await catalog.ApplySettingsAsync(project, settings, command.Actor, cancellationToken)),
            { Kind: TenantAuthorityKinds.Tenant or TenantAuthorityKinds.Personal, Tenant: { } tenant } => TenantAuthorityReplies.From(
                await catalog.ApplyEnsureAsync(project, command.Kind, tenant, command.Actor, command.PreferredRegion, cancellationToken)),
            { Kind: TenantAuthorityKinds.TenantDatabase, TenantId: { Length: > 0 } tenantId, Database: { } spec } => TenantAuthorityReplies.From(
                await catalog.ApplyTenantDatabaseAsync(project, tenantId, spec, command.Actor, command.PreferredRegion, cancellationToken)),
            { Kind: TenantAuthorityKinds.Database, DatabaseName: { Length: > 0 } name } => TenantAuthorityReplies.From(
                await databases.ApplyAsync(project, name, command.Regions, command.Actor, command.PreferredRegion, cancellationToken)),
            { } unknown => new TenantAuthorityReply(TenantAuthorityStatuses.Invalid, $"Unsupported tenancy command '{unknown.Kind}'."),
        };
}
