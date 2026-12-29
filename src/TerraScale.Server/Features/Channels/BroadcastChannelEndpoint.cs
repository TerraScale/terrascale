using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed class BroadcastChannelEndpoint(DatabaseAccess dbAccess, ChannelHub? hub = null) : Endpoint<ChannelBroadcastRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/channels/{channel}/broadcast");
        Alias("/databases/{database}/channels/{channel}/broadcast");
        AuthenticateInHandler();
        Metadata(ChannelsRoute.Instance);
        Tags("Channels");
        Summary("Broadcast to channel");
        Description("Delivers an event and any JSON data to every subscriber of the channel on every node. Messages are not stored. Requires the write scope for API keys.");
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ChannelBroadcastResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
    }

    public override async ValueTask<IResult> HandleAsync(ChannelBroadcastRequest request, CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.");
        }

        var channel = DatabaseAccess.RouteValue(HttpContext, "channel");
        if (!ChannelNames.IsValid(channel))
        {
            return ChannelEndpointSupport.InvalidChannel();
        }

        if (!ChannelNames.IsValidEvent(request.Event))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"event must be 1 to {ChannelNames.MaxEventLength} characters.");
        }

        if (request.Data is { ValueKind: not JsonValueKind.Undefined } data && System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(data).Length > hub.Config.MaxFrameBytes)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", $"data is limited to {hub.Config.MaxFrameBytes} bytes.");
        }

        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => ChannelEndpointSupport.Denied(denied),
            AuthorizedDatabase database => PublishAuthorized(hub, database, channel, request),
        };
    }

    private static IResult PublishAuthorized(ChannelHub hub, AuthorizedDatabase database, string channel, ChannelBroadcastRequest request)
    {
        var scope = ChannelEndpointSupport.Scope(database);
        var dataBytes = request.Data is { ValueKind: not JsonValueKind.Undefined } payload
            ? System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(payload).Length
            : 0;
        if (!hub.TryTakeProjectInbound(scope.ProjectId))
        {
            hub.RecordProjectError(scope, ChannelCloseCodes.RateLimited);
            return RequestAuth.ErrorResult(StatusCodes.Status429TooManyRequests, "rate_limited", "Project channel broadcast rate limit exceeded.");
        }

        hub.RecordProjectTraffic(scope, 1, 0, dataBytes, 0);
        return Results.Json(
            new ChannelBroadcastResponse(hub.Broadcast(scope, channel, request.Event, request.Data)),
            ServerJson.Options);
    }
}
