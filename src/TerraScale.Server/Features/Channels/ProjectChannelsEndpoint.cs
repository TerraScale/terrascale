using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed class ProjectChannelsEndpoint(RequestAuth auth, ChannelHub? hub = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/channels");
        AuthenticateInHandler();
        Metadata(ChannelsRoute.Instance);
        Tags("Channels");
        Summary("List project channels");
        Description("Lists active realtime channels, live connections, presence, traffic counters, errors, and effective plan limits across all databases of the project on the node that served the request. Requires the live read scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ChannelsProjectResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.");
        }

        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        if (access is AccessDenied denied)
        {
            return ChannelEndpointSupport.Denied(denied);
        }

        var database = HttpContext.Request.Query["database"].ToString();
        return Results.Json(hub.ListProject(projectId, database.Length > 0 ? database : null), ServerJson.Options);
    }
}
