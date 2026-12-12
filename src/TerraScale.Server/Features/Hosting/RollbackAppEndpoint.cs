using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class RollbackAppEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null)
    : Endpoint<RollbackAppRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/rollback");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Roll back app");
        Description("Activates the requested release or the previous release when no version is specified. Requires the admin scope for API keys.");
        Produces<HostedAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(RollbackAppRequest request, CancellationToken cancellationToken)
    {
        if (apps is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await RollbackAsync(apps, granted.Project.Id, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> RollbackAsync(AppService service, string projectId, RollbackAppRequest request, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var result = await service.RollbackAsync(key, request, cancellationToken);
        return await AppEndpointSupport.RecordReleaseAsync(HttpContext, audit, key, AuditActions.AppRolledBack, result);
    }
}
