using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record TenantRemoved(string TenantId);

public sealed record TenantHasBuckets;

public readonly union TenantRemovalOutcome(
    TenantRemoved,
    TenantHasBuckets,
    TenantDatabaseNames,
    SystemNotFound,
    SystemStorageError,
    TenancyAuthorityUnavailable);

public sealed class TenantRemoval(
    SystemStore systemStore,
    FileCatalogStore catalog,
    TenantCatalog tenants,
    ServerConfig config,
    TenantAuthority authority,
    TenantAuthorityClient authorityClient,
    TenantAudit audit)
{
    public async ValueTask<TenantRemovalOutcome> RemoveAsync(
        ProjectInfo project,
        string tenantId,
        TenantAuditActor actor,
        CancellationToken cancellationToken) =>
        authority.Resolve() switch
        {
            TenantAuthorityLocal => await ApplyAsync(project, tenantId, actor, cancellationToken),
            TenantAuthorityRemote remote => await authorityClient.SendAsync(
                    remote.Peer,
                    new TenantAuthorityCommand(TenantAuthorityKinds.TenantDelete, project.Id, remote.Peer.Node, config.Region, actor, TenantId: tenantId),
                    cancellationToken) switch
                {
                    TenantAuthorityReply reply => TenantAuthorityReplies.ToRemoval(reply, tenantId),
                    TenancyAuthorityUnavailable unavailable => unavailable,
                },
            TenancyAuthorityUnavailable unavailable => unavailable,
        };

    internal async ValueTask<TenantRemovalOutcome> ApplyAsync(
        ProjectInfo project,
        string tenantId,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        using var gate = await systemStore.AcquireProjectDatabasesGateAsync(project.Id, cancellationToken);
        if (await tenants.FileCatalogRefusalAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        return await systemStore.ListTenantDatabaseNamesAsync(project.Id, tenantId, cancellationToken) switch
        {
            TenantDatabaseNames { Total: > 0 } remaining => remaining,
            TenantDatabaseNames => await systemStore.GetTenantAsync(project.Id, tenantId, cancellationToken) switch
            {
                TenantInfo tenant => await catalog.ListBucketsAsync(project.Id, 1, null, cancellationToken, tenant.Id) switch
                {
                    FileBucketListPage { Items.Count: > 0 } => new TenantHasBuckets(),
                    FileBucketListPage => await RemoveEmptyAsync(tenant, actor),
                    FileCatalogStorageError error => new SystemStorageError(error.Message),
                },
                SystemNotFound notFound => notFound,
                SystemStorageError error => error,
            },
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantRemovalOutcome> RemoveEmptyAsync(TenantInfo tenant, TenantAuditActor actor) =>
        await systemStore.RevokeTenantKeysAsync(tenant.ProjectId, tenant.Id, CancellationToken.None) switch
        {
            TenantKeysRevoked keys => await systemStore.RemoveTenantRecordAsync(tenant, Entry(tenant, keys, actor), CancellationToken.None) switch
            {
                TenantRecordRemoved => new TenantRemoved(tenant.Id),
                SystemNotFound notFound => notFound,
                SystemStorageError error => error,
            },
            SystemStorageError error => error,
        };

    private System.Text.Json.JsonElement Entry(TenantInfo tenant, TenantKeysRevoked keys, TenantAuditActor actor) =>
        audit.Entry(
            tenant.ProjectId,
            actor,
            AuditActions.TenantDeleted,
            AuditTargets.Tenant,
            tenant.Id,
            AuditStore.Details(
                ("type", tenant.Type),
                ("externalId", tenant.ExternalId),
                ("keysRevoked", keys.Revoked.ToString(CultureInfo.InvariantCulture)),
                ("keysNarrowed", keys.Narrowed.ToString(CultureInfo.InvariantCulture))));
}

public sealed class DeleteTenantEndpoint(RequestAuth auth, TenantRemoval removal, TenantAudit audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/tenants/{tenantId}");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Delete tenant");
        Description("Permanently deletes a tenant that has no databases or buckets. This cannot be undone. While the tenant still has databases the answer is 409 tenant_has_databases with their names in databases (at most 100, the message has the total) and nothing changes; delete them first. Remaining buckets return 409 tenant_has_buckets. API keys that reach only this tenant are revoked, other keys lose it from their list, and its tenant tokens stop working. App users and their accounts stay. The type and external ID are free at once: ensuring them again creates a new tenant with another ID. Repeating the call answers 404 tenant_not_found, so a repeat after a lost answer is safe. Requires a project admin session, or an API key with tenancy:manage for all tenants; a key limited to chosen tenants answers 403.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess when await TenancyHttp.LimitedAccessAsync(auth, HttpContext, cancellationToken) is not null => TenancyHttp.DeleteNeedsAllTenants(),
            AuthorizedProjectAccess granted => TenancyHttp.PlatformProtected(granted.Project) ?? await removal.RemoveAsync(
                    granted.Project,
                    TenancyHttp.TenantId(HttpContext),
                    await audit.ActorAsync(HttpContext, cancellationToken),
                    cancellationToken) switch
            {
                TenantRemoved removed => TenancyHttp.Ok(new DeletedResponse(removed.TenantId)),
                TenantHasBuckets => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "tenant_has_buckets", "Delete the tenant's buckets before deleting the tenant."),
                TenantDatabaseNames remaining => TenancyHttp.HasDatabases(remaining),
                SystemNotFound notFound => TenancyHttp.NotFound(notFound),
                SystemStorageError error => TenancyHttp.Storage(error),
                TenancyAuthorityUnavailable unavailable => TenancyHttp.AuthorityUnavailable(unavailable),
            },
        };
    }
}
