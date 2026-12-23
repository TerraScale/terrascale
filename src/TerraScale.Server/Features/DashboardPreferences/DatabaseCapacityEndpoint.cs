using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed record DatabaseCapacity(
    long? Used,
    long? Limit,
    long? Standard = null,
    long? Tenant = null,
    long? People = null,
    long? Personal = null,
    long? Tenants = null);

public sealed class DatabaseCapacityEndpoint(RequestAuth auth, BillingStore billing) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/dashboard/database-capacity");
        AuthenticateInHandler();
        Tags("Dashboard");
        Summary("Get database capacity");
        Description("Returns database counts and the project limit for a console session. The limit is omitted for unlimited plans. Project admins also get the standard, tenant and personal database counts, and the number of people and tenants, which includes tenants without databases.");
        Produces<DatabaseCapacity>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await HandleAuthorizedAsync(granted.Project, cancellationToken),
        };
    }

    private async ValueTask<IResult> HandleAuthorizedAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        var includeBreakdown = caller switch
        {
            AuthenticatedUser user when PlatformIdentity.IsPlatformProject(project.Id) =>
                string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal),
            AuthenticatedUser => ProjectRoles.Parse(project.Role) >= ProjectRole.Admin,
            AuthenticatedApiKey key when !PlatformIdentity.IsPlatformProject(project.Id) =>
                key.Scopes.HasFlag(ApiKeyScopes.DbAdmin),
            AuthenticatedApiKey => false,
            UnauthorizedCaller => false,
        };

        return await billing.GetDatabaseCapacityAsync(project.OwnerId, project.Id, includeBreakdown, cancellationToken) switch
        {
            ProjectDatabaseCapacity capacity => Results.Json(
                new DatabaseCapacity(
                    capacity.Used,
                    capacity.Limit,
                    capacity.Standard,
                    capacity.Tenant,
                    capacity.People,
                    capacity.Personal,
                    capacity.Tenants),
                ServerJson.Options),
            BillingStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
    }
}
