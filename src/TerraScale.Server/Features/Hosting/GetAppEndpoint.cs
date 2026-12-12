using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class GetAppEndpoint(RequestAuth auth, AppService? apps = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app");
        Description("Returns an app's URL, active version and release history. Requires the read scope for API keys.");
        Produces<HostedAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedProjectAccess granted => await GetAsync(apps, granted.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<IResult> GetAsync(AppService service, string projectId, CancellationToken cancellationToken)
    {
        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var result = await service.GetAsync(key, cancellationToken);
        return result switch
        {
            HostedAppInfo info => Results.Json(info, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
