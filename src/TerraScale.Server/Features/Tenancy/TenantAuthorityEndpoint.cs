using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed class TenantAuthorityEndpoint(
    PeerAuth peerAuth,
    TenantAuthority authority,
    TenantCatalog catalog,
    TenantAuthorityDatabases databases,
    TenantRemoval removal,
    TenantSchemaPublisher publisher,
    SystemStore systemStore,
    DocumentEngine engine,
    ReplicationCoordinator coordinator) : Endpoint<TenantAuthorityCommand, IResult>
{
    private const int InlineSystemOpsLimit = 64;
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
            ProjectInfo found => await AttachSystemOpsAsync(
                await DispatchAsync(found, command, fromNode, cancellationToken),
                command,
                fromNode,
                cancellationToken),
            SystemNotFound => TenantAuthorityReplies.Unavailable(TenantAuthority.Syncing()),
            SystemStorageError error => TenantAuthorityReplies.Storage(error),
        };
    }

    private async ValueTask<TenantAuthorityReply> AttachSystemOpsAsync(
        TenantAuthorityReply reply,
        TenantAuthorityCommand command,
        string fromNode,
        CancellationToken cancellationToken)
    {
        if (reply.Status != TenantAuthorityStatuses.Ok
            || command.SystemSinceSeq is not { } since
            || since < 0
            || !PlatformReplication.AdmitsRequester(HttpContext, SystemStore.SystemDb))
        {
            return reply;
        }

        if (await RestoreEpochGuard.RefuseUnadoptedExportAsync(coordinator, SystemStore.SystemDb, cancellationToken) is not null)
        {
            return reply;
        }

        var pulled = await engine.PullOpLogBatchAsync(
            SystemStore.SystemDb,
            since,
            InlineSystemOpsLimit,
            ReplicationCompression.PullPagePayloadBytes(engine.MaxDocumentBytes),
            cancellationToken);
        if (pulled is not OpLogBatch batch)
        {
            return reply;
        }

        coordinator.NotePeerPulled(SystemStore.SystemDb, fromNode, since, batch.RestoreEpoch);
        return reply with
        {
            SystemOps = batch.Entries,
            SystemHasMore = batch.HasMore,
            SystemRestoreEpoch = batch.RestoreEpoch,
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

    private async ValueTask<TenantEnsureRoutedOutcome> EnsureForOlderServerAsync(
        ProjectInfo project,
        EnsureTenantRequest request,
        TenantAuthorityCommand command,
        CancellationToken cancellationToken)
    {
        var tenant = TenancyRules.TrimIdentity(request);
        var firstId = TenantIdentity.TenantId(project.Id, tenant.Type, tenant.ExternalId);
        var ensured = await catalog.ApplyEnsureAsync(project, command.Kind, tenant, firstId, command.Actor, command.PreferredRegion, cancellationToken);
        return ensured is SystemConflict conflict && conflict == TenantCatalog.RequiredTenantDeleted ? TenantAuthority.NameUpdating() : ensured;
    }

    private async ValueTask<TenantRemovalOutcome> RemoveAsync(
        ProjectInfo project,
        string tenantId,
        TenantAuditActor actor,
        string fromNode,
        CancellationToken cancellationToken)
    {
        var removed = await removal.ApplyAsync(project, tenantId, actor, cancellationToken);
        return removed is TenantDatabaseNames && fromNode.Length > 0 && await coordinator.PullSystemFromPeerAsync(fromNode, cancellationToken)
            ? await removal.ApplyAsync(project, tenantId, actor, cancellationToken)
            : removed;
    }

    private async ValueTask<TenantAuthorityReply> CreateBucketAsync(
        ProjectInfo project,
        string tenantId,
        string name,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        var scope = coordinator.CurrentCommitScope ?? coordinator.BeginCommitScope();
        var result = await catalog.ApplyBucketAsync(project, tenantId, name, actor, cancellationToken);
        return TenantAuthorityReplies.From(result) with { FileBookmark = scope.Resolve(FileCatalogStore.BookmarkDatabaseKey) };
    }

    private async ValueTask<TenantAuthorityReply> DispatchAsync(ProjectInfo project, TenantAuthorityCommand command, string fromNode, CancellationToken cancellationToken) =>
        command switch
        {
            { Kind: TenantAuthorityKinds.Schema, Schema: { } schema } =>
                await publisher.PublishLocalAsync(project, schema, command.Actor, cancellationToken),
            { Kind: TenantAuthorityKinds.Settings or TenantAuthorityKinds.ConsistentSettings, Settings: { } settings } => TenantAuthorityReplies.From(
                await catalog.ApplySettingsAsync(project, settings, command.Actor, cancellationToken)),
            { Kind: TenantAuthorityKinds.Tenant, KnowsLaterTenantIds: false, Tenant: { } tenant } => TenantAuthorityReplies.From(
                await EnsureForOlderServerAsync(project, tenant, command, cancellationToken)),
            { Kind: TenantAuthorityKinds.Tenant or TenantAuthorityKinds.Personal, Tenant: { } tenant } => TenantAuthorityReplies.From(
                await catalog.ApplyEnsureAsync(project, command.Kind, tenant, command.TenantId, command.Actor, command.PreferredRegion, cancellationToken)),
            { Kind: TenantAuthorityKinds.TenantDatabase or TenantAuthorityKinds.ConsistentTenantDatabase, TenantId: { Length: > 0 } tenantId, Database: { } spec } => TenantAuthorityReplies.From(
                await catalog.ApplyTenantDatabaseAsync(project, tenantId, spec, command.Actor, command.PreferredRegion, cancellationToken)),
            { Kind: TenantAuthorityKinds.Database or TenantAuthorityKinds.ConsistentDatabase, DatabaseName: { Length: > 0 } name } => TenantAuthorityReplies.From(
                await databases.ApplyAsync(project, name, command.Regions, command.Consistency ?? DatabaseConsistency.Eventual, command.Actor, command.PreferredRegion, cancellationToken)),
            { Kind: TenantAuthorityKinds.TenantBucket, TenantId: { Length: > 0 } tenantId, BucketName: { } bucket } =>
                await CreateBucketAsync(project, tenantId, bucket, command.Actor, cancellationToken),
            { Kind: TenantAuthorityKinds.TenantDelete, TenantId: { Length: > 0 } tenantId } => TenantAuthorityReplies.From(
                await RemoveAsync(project, tenantId, command.Actor, fromNode, cancellationToken)),
            { } unknown => new TenantAuthorityReply(TenantAuthorityStatuses.Invalid, $"Unsupported tenancy command '{unknown.Kind}'."),
        };
}
