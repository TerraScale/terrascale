using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed class ListChannelsEndpoint(DatabaseAccess dbAccess, ChannelHub? hub = null) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/channels");
        Alias("/databases/{database}/channels");
        AuthenticateInHandler();
        Metadata(ChannelsRoute.Instance);
        Tags("Channels");
        Summary("List channels");
        Description("Lists the channels active on the node that served the request, with local subscribers, known local and remote presence members and messages published through this node. Requires the read scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ChannelListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.");
        }

        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => ChannelEndpointSupport.Denied(denied),
            AuthorizedDatabase database => Results.Json(new ChannelListResponse(hub.List(ChannelEndpointSupport.Scope(database))), ServerJson.Options),
        };
    }
}
