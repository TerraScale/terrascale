using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed class GetTenancyEndpoint(RequestAuth auth, TenantCatalog catalog) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/tenancy");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Get tenancy settings");
        Description("Returns the project's tenant types, typed tenant fields and default tenant databases. Projects that have not opted in return personalDatabases false and no types. Requires a project admin session or an admin API key.");
        Produces<TenancySettings>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await catalog.GetSettingsAsync(granted.Project.Id, cancellationToken) switch
            {
                TenancySettings settings => TenancyHttp.Ok(settings),
                SystemStorageError error => TenancyHttp.Storage(error),
            },
        };
    }
}

public sealed class UpdateTenancyEndpoint(RequestAuth auth, TenantCatalog catalog, TenantAudit audit) : Endpoint<TenancySettings, IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/tenancy");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Update tenancy settings");
        Description("Replaces the project's tenant types. Each type has a key such as person or organization or a custom key, a label, typed fields and default databases that are reserved when a tenant is ensured. Pinned schema templates must already exist. Requires a project admin session or an admin API key.");
        Produces<TenancySettings>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(TenancySettings request, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => TenancyHttp.PlatformProtected(granted.Project) ?? await catalog.UpdateSettingsAsync(
                    granted.Project,
                    request,
                    await audit.ActorAsync(HttpContext, cancellationToken),
                    cancellationToken) switch
            {
                TenancySettings settings => TenancyHttp.Ok(settings),
                SystemValidation invalid => TenancyHttp.Invalid(invalid),
                SystemConflict conflict => TenancyHttp.Conflict(conflict),
                SystemStorageError error => TenancyHttp.Storage(error),
                TenancyAuthorityUnavailable unavailable => TenancyHttp.AuthorityUnavailable(unavailable),
            },
        };
    }
}

public sealed class ListTenantsEndpoint(RequestAuth auth, TenantCatalog catalog) : Endpoint<TenantDirectoryQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/tenants");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("List tenants");
        Description("Lists the project's tenants ordered by name with each tenant's database count. search matches a display name prefix, an exact external ID, an exact tenant ID, and for the verified platform owner on the platform project an exact console account email or user ID. type filters by tenant type, and limit (1-200, default 50) with the opaque nextCursor pages through large directories. Requires a project admin session or an admin API key.");
        Produces<TenantListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(TenantDirectoryQuery request, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await ListForProjectAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListForProjectAsync(
        ProjectInfo project,
        TenantDirectoryQuery request,
        CancellationToken cancellationToken)
    {
        string? platformOwnerUserId = null;
        if (project.IsPlatform)
        {
            var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
            if (caller is AuthenticatedUser user && string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal))
            {
                platformOwnerUserId = user.UserId;
            }
        }

        var limited = await TenancyHttp.LimitedAccessAsync(auth, HttpContext, cancellationToken);
        return await catalog.ListTenantsAsync(project.Id, request, platformOwnerUserId, cancellationToken) switch
        {
            TenantListResponse page when limited is not null => TenancyHttp.Ok(page with { Items = [.. page.Items.Where(limited.Matches)] }),
            TenantListResponse page => TenancyHttp.Ok(page),
            SystemValidation invalid => TenancyHttp.Invalid(invalid),
            SystemStorageError error => TenancyHttp.Storage(error),
        };
    }
}

public sealed class EnsureTenantEndpoint(RequestAuth auth, TenantCatalog catalog, TenantAudit audit) : Endpoint<EnsureTenantRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/tenants");
        Alias("/tenants");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Ensure tenant");
        Description("Returns the tenant with this type and external ID, creating it and reserving its type's default databases when it does not exist yet. Retrying the same request returns the same tenant and counts its databases once. A displayName that differs from the stored one renames the tenant; leave displayName out to keep the name. It is required for a new tenant. Requires a project admin session or an admin API key.");
        Produces<TenantInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(EnsureTenantRequest request, CancellationToken cancellationToken)
    {
        var tenant = TenancyRules.TrimIdentity(request);
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await EnsureAsync(granted, tenant, cancellationToken),
        };
    }

    private async ValueTask<IResult> EnsureAsync(AuthorizedProjectAccess granted, EnsureTenantRequest tenant, CancellationToken cancellationToken)
    {
        string? requiredTenantId = null;
        if (await TenancyHttp.LimitedAccessAsync(auth, HttpContext, cancellationToken) is { } limited && !limited.MatchesName(tenant.Type, tenant.ExternalId))
        {
            switch (await catalog.TenantIdForAsync(granted.Project.Id, tenant, cancellationToken))
            {
                case string id when limited.Matches(id, tenant.Type, tenant.ExternalId):
                    requiredTenantId = id;
                    break;
                case string:
                    return TenancyHttp.OutsideKeyTenants();
                case SystemStorageError error:
                    return TenancyHttp.Storage(error);
            }
        }

        return TenancyHttp.PlatformProtected(granted.Project) ?? await catalog.EnsureTenantAsync(
                granted.Project,
                tenant,
                requiredTenantId,
                await audit.ActorAsync(HttpContext, cancellationToken),
                cancellationToken) switch
        {
            TenantProvisioned provisioned => TenancyHttp.Ok(provisioned.Tenant),
            TenancyNotEnabled notEnabled => TenancyHttp.NotEnabled(notEnabled),
            SystemValidation invalid => TenancyHttp.Invalid(invalid),
            SystemConflict conflict => TenancyHttp.Conflict(conflict),
            TenancyFeatureDisabled => TenancyHttp.FeatureDisabled(),
            PlanLimitExceeded exceeded => TenancyHttp.LimitExceeded(exceeded),
            SystemStorageError error => TenancyHttp.Storage(error),
            TenancyAuthorityUnavailable unavailable => TenancyHttp.AuthorityUnavailable(unavailable),
        };
    }
}

public sealed class GetTenantEndpoint(RequestAuth auth, TenantCatalog catalog) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/tenants/{tenantId}");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Get tenant");
        Description("Returns one tenant by ID including its database count. Requires a project admin session or an admin API key.");
        Produces<TenantInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await catalog.GetTenantAsync(granted.Project.Id, TenancyHttp.TenantId(HttpContext), cancellationToken) switch
            {
                TenantInfo tenant when await TenancyHttp.LimitedAccessAsync(auth, HttpContext, cancellationToken) is { } limited && !limited.Matches(tenant) =>
                    TenancyHttp.HiddenTenant(tenant.Id),
                TenantInfo tenant => TenancyHttp.Ok(tenant),
                SystemNotFound notFound => TenancyHttp.NotFound(notFound),
                SystemStorageError error => TenancyHttp.Storage(error),
            },
        };
    }
}

public sealed class CreateTenantDatabaseEndpoint(RequestAuth auth, TenantCatalog catalog, TenantAudit audit) : Endpoint<TenantDatabaseSpec, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/tenants/{tenantId}/databases");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Ensure tenant database");
        Description("Returns the tenant's database for this environment, service and name, reserving it when it does not exist yet. A pinned schema template starts the database in the pending state; otherwise it is ready. Retrying the same request returns the same database and counts it once. Requires a project admin session or an admin API key.");
        Produces<DatabaseInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(TenantDatabaseSpec request, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted when await OutsideLimitedKeyAsync(granted.Project.Id, cancellationToken) is { } hidden => hidden,
            AuthorizedProjectAccess granted => TenancyHttp.PlatformProtected(granted.Project) ?? await catalog.CreateTenantDatabaseAsync(
                    granted.Project,
                    TenancyHttp.TenantId(HttpContext),
                    request,
                    await audit.ActorAsync(HttpContext, cancellationToken),
                    cancellationToken) switch
            {
                DatabaseInfo database => TenancyHttp.Ok(database),
                SystemValidation invalid => TenancyHttp.Invalid(invalid),
                SystemNotFound notFound => TenancyHttp.NotFound(notFound),
                SystemConflict conflict => TenancyHttp.Conflict(conflict),
                TenancyFeatureDisabled => TenancyHttp.FeatureDisabled(),
                PlanLimitExceeded exceeded => TenancyHttp.LimitExceeded(exceeded),
                SystemStorageError error => TenancyHttp.Storage(error),
                TenancyAuthorityUnavailable unavailable => TenancyHttp.AuthorityUnavailable(unavailable),
            },
        };
    }

    private async ValueTask<IResult?> OutsideLimitedKeyAsync(string projectId, CancellationToken cancellationToken)
    {
        if (await TenancyHttp.LimitedAccessAsync(auth, HttpContext, cancellationToken) is not { } limited)
        {
            return null;
        }

        var tenantId = TenancyHttp.TenantId(HttpContext);
        return await catalog.GetTenantAsync(projectId, tenantId, cancellationToken) switch
        {
            TenantInfo tenant when limited.Matches(tenant) => null,
            TenantInfo => TenancyHttp.HiddenTenant(tenantId),
            SystemNotFound notFound => TenancyHttp.NotFound(notFound),
            SystemStorageError error => TenancyHttp.Storage(error),
        };
    }
}
