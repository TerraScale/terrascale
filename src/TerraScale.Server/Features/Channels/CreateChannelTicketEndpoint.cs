using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed class CreateChannelTicketEndpoint(
    DatabaseAccess dbAccess,
    RequestAuth auth,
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
        Description("Issues a short-lived, single-use ticket (30 seconds) scoped to the target database for browser WebSocket upgrades. Send the ticket as the Sec-WebSocket-Protocol subprotocol 'terrascale.ticket.<ticket>' alongside 'terrascale.v1'. Never pass credentials or tickets in the WebSocket URL.");
        Produces<ChannelTicketResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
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

        var scope = ChannelEndpointSupport.Scope(database);
        var ticket = hub.IssueTicket(scope, database.Project.OwnerId, credential);
        if (ticket is null)
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status429TooManyRequests,
                "ticket_capacity",
                "Too many pending channel tickets; retry shortly.");
        }

        HttpContext.Response.Headers.CacheControl = "no-store";
        return Results.Ok(ticket);
    }
}
