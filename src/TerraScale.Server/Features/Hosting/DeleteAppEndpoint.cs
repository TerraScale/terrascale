using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed record DeletedAppResponse(string Id);

public sealed class DeleteAppEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/apps/{app}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete app");
        Description("Deletes the app, its releases and its stored state. Requires the admin scope for API keys.");
        Produces<DeletedAppResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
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
            AuthorizedProjectAccess granted => await AppEndpointSupport.ApplyAsync(
                HttpContext, apps, audit, new AppMutation(
                    new AppKey(granted.Project.Id, DatabaseAccess.RouteValue(HttpContext, "app")), Delete: true), cancellationToken),
        };
    }
}
