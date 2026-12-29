using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed class RealtimeModule(AppRooms rooms) : IAppHostModule
{
    private static readonly JsonElement AcceptedResult =
        JsonSerializer.SerializeToElement(new { delivered = "accepted" }, HostingJson.Options);

    public string Name => "ts_realtime";

    public ValueTask<HostCallResult> CallAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (!string.Equals(request.Op, "publish", StringComparison.Ordinal))
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Unknown realtime operation."));
        }

        if (request.Meta.ValueKind != JsonValueKind.Object)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Request metadata must be an object."));
        }

        if (!request.Meta.TryGetProperty("room", out var roomElement) || roomElement.ValueKind != JsonValueKind.String
            || roomElement.GetString() is not { } room)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("A room string is required."));
        }

        if (!request.Meta.TryGetProperty("event", out var eventElement) || eventElement.ValueKind != JsonValueKind.String
            || eventElement.GetString() is not { } eventName)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("An event string is required."));
        }

        var data = request.Meta.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Undefined
            ? dataElement
            : default;

        var message = new AppRoomMessage(room, eventName, data, request.Body, Binary: false);
        var outcome = rooms.TryPublish(invocation.Key, message);
        return ValueTask.FromResult<HostCallResult>(outcome switch
        {
            RoomPublished => new HostAnswer(AcceptedResult),
            RoomPublishRejected rejected => rejected.Reason switch
            {
                RoomRejectReason.MessageTooLarge or RoomRejectReason.RateLimited => HostFailure.Limit(rejected.Message),
                RoomRejectReason.Disposed => HostFailure.Unavailable(rejected.Message),
                RoomRejectReason.InvalidApp
                    or RoomRejectReason.InvalidRoom
                    or RoomRejectReason.InvalidEvent
                    or RoomRejectReason.RoomLimitReached
                    or RoomRejectReason.ListenerLimitReached
                    or _ => HostFailure.Invalid(rejected.Message),
            },
        });
    }
}
