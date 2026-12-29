using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed class GetPersonalTenantEndpoint(RequestAuth auth, SystemStore systemStore, TenantCatalog catalog) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/users/{userId}/tenant");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Find a hosted user's personal tenant");
        Description("Looks up the personal tenant reserved for a hosted app user. Requires a project admin session or an admin key. Returns 404 until provisioning completes.");
        Produces<TenantInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await FindAsync(granted.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<IResult> FindAsync(string projectId, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var userId = DatabaseAccess.RouteValue(HttpContext, "userId");
        var externalId = TenantIdentity.PersonalExternalId(key.Id, userId);
        return await systemStore.FindPersonalTenantAsync(projectId, externalId, cancellationToken) switch
        {
            TenantInfo found => await ReadAsync(projectId, found.Id, externalId, cancellationToken),
            SystemNotFound => TenancyHttp.NotFound(new SystemNotFound("No personal tenant is available for this app user.")),
            SystemStorageError error => TenancyHttp.Storage(error),
        };
    }

    private async ValueTask<IResult> ReadAsync(string projectId, string tenantId, string externalId, CancellationToken cancellationToken) =>
        await catalog.GetTenantAsync(projectId, tenantId, cancellationToken) switch
        {
            TenantInfo tenant when tenant.Type == TenancyRules.PersonType && tenant.ExternalId == externalId => TenancyHttp.Ok(tenant),
            TenantInfo or SystemNotFound => TenancyHttp.NotFound(new SystemNotFound("No personal tenant is available for this app user.")),
            SystemStorageError error => TenancyHttp.Storage(error),
        };
}
