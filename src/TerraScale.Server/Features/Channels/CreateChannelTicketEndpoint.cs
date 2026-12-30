using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed class CreateChannelTicketEndpoint(
    DatabaseAccess dbAccess,
    RequestAuth auth,
    ChannelTicketStore tickets,
    ChannelHub? hub = null) : EndpointWithoutRequest<IResult>
{
    private const ApiKeyScopes RequiredScopes = ApiKeyScopes.LiveRead | ApiKeyScopes.DbWrite;

    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/channels/ticket");
        Alias("/databases/{database}/channels/ticket");
        AuthenticateInHandler();
        Metadata(ChannelsRoute.Instance);
        Tags("Channels");
        Summary("Create channel ticket");
        Description("Issues a ticket for one browser WebSocket upgrade on the target database. It is valid for 30 seconds on every server, and a server accepts it once. Send the ticket as the Sec-WebSocket-Protocol subprotocol 'terrascale.ticket.<ticket>' alongside 'terrascale.v1'. Never pass credentials or tickets in the WebSocket URL.");
        Produces<ChannelTicketResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.");
        }

        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        if (access is AccessDenied denied)
        {
            return ChannelEndpointSupport.Denied(denied);
        }

        if (access is not AuthorizedDatabase database)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, ChannelCloseCodes.Unauthorized, "Authentication is required.");
        }
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        switch (caller)
        {
            case AuthenticatedApiKey key when (key.Scopes & RequiredScopes) != RequiredScopes:
                hub.RecordProjectError(ChannelEndpointSupport.Scope(database), ChannelCloseCodes.InsufficientScope);
                return RequestAuth.ErrorResult(
                    StatusCodes.Status403Forbidden,
                    ChannelCloseCodes.InsufficientScope,
                    "Channel tickets require an API key with the live read and database write scopes.");
            case UnauthorizedCaller:
                return RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, ChannelCloseCodes.Unauthorized, "Authentication is required.");
        }

        var credential = RequestAuth.ExtractToken(HttpContext);
        if (string.IsNullOrEmpty(credential))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, ChannelCloseCodes.Unauthorized, "Authentication is required.");
        }

        var ticket = tickets.Issue(ChannelEndpointSupport.Scope(database).Key, credential);
        HttpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(ticket);
    }
}
