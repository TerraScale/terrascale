using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class ListAppsEndpoint(RequestAuth auth, AppService? apps = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List apps");
        Description("Lists the project's hosted apps and their releases. Requires the read scope for API keys.");
        Produces<HostedAppList>(StatusCodes.Status200OK);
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
            AuthorizedProjectAccess granted => (await apps.ListAsync(granted.Project.Id, cancellationToken)) switch
            {
                HostedAppList list => Results.Json(list, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            },
        };
    }
}
