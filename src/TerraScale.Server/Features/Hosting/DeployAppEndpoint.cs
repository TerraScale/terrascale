using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class DeployAppEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null)
    : Endpoint<DeployAppRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/deploy");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Deploy app");
        Description("Deploys a base64-encoded WebAssembly component, optionally gzip-compressed. Requires the admin scope for API keys.");
        Produces<HostedAppInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(DeployAppRequest request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess granted => await AppEndpointSupport.ApplyAsync(
                HttpContext, apps, audit, new AppMutation(
                    new AppKey(granted.Project.Id, DatabaseAccess.RouteValue(HttpContext, "app")), Deploy: request), cancellationToken),
        };
    }
}
