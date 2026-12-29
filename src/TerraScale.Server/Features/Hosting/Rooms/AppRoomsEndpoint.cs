using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed class AppRoomsEndpoint(PeerAuth auth, AppRoomRelay? relay = null, RoomOptions? options = null) : EndpointWithoutRequest<IResult>
{
    internal const string Path = "internal/hosting/rooms";

    private readonly RoomOptions _options = options ?? new RoomOptions();

    public override void Configure()
    {
        Post("/" + Path);
        AuthenticateInHandler();
        Tags("App hosting");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<RoomRelayResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        auth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => ValueTask.FromResult(PeerAuth.UnauthorizedResult(denied)),
            PeerRefused refused => ValueTask.FromResult(PeerAuth.RefusedResult(refused)),
            PeerAuthorized => relay is null ? ValueTask.FromResult(AppEndpointSupport.Disabled()) : AcceptAsync(relay, cancellationToken),
        };

    private async ValueTask<IResult> AcceptAsync(AppRoomRelay activeRelay, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.ContentLength is { } length && length > _options.MaxInboundBodyBytes)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The room relay batch exceeds the size limit.");
        }

        return await RoomWireValidation.ReadBoundedAsync(HttpContext.Request.Body, _options.MaxInboundBodyBytes, cancellationToken).ConfigureAwait(false) switch
        {
            RoomBodyTooLarge => PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The room relay batch exceeds the size limit."),
            RoomBodyBytes body => await ProcessAsync(activeRelay, body.Data, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ProcessAsync(AppRoomRelay activeRelay, byte[] bytes, CancellationToken cancellationToken)
    {
        RoomRelayRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<RoomRelayRequest>(bytes, ServerJson.Options);
        }
        catch (JsonException)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid room relay JSON payload.");
        }

        if (RoomWireValidation.ValidateRequest(request, _options) is { } validationError)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", validationError);
        }

        var headerNode = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (headerNode.Length > 0 && !string.Equals(headerNode, request!.OriginNode, StringComparison.Ordinal))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "The peer node header does not match originNode.");
        }

        var response = await activeRelay.ReceiveBatchAsync(headerNode, request!, cancellationToken).ConfigureAwait(false);
        return Results.Json(response, ServerJson.Options);
    }
}
