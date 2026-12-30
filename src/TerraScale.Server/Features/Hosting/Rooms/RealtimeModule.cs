using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge.Cache;

namespace TerraScale.Server.Features.Hosting.Rooms;

public readonly record struct ScopedRoom(string Room);
public readonly record struct ScopedRoomRejected(string Code, string Message);
public readonly union ScopedRoomOutcome(ScopedRoom, ScopedRoomRejected);

public static class AppRoomScope
{
    public const string TenantPrefix = "t:";

    public static bool IsTenancyRequired(AppManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Tenancy is { Required: true };
    }

    public static ScopedRoomOutcome Resolve(AppManifest manifest, AppTenant? tenant, string room)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!RoomValidation.IsValidRoomName(room))
        {
            return new ScopedRoomRejected("invalid_request", "The room name is invalid.");
        }

        if (!IsTenancyRequired(manifest))
        {
            return new ScopedRoom(room);
        }

        if (tenant is null || string.IsNullOrEmpty(tenant.Id))
        {
            return new ScopedRoomRejected("forbidden", "A tenant is required to access rooms for this application.");
        }

        if (tenant.Id.Contains(':'))
        {
            return new ScopedRoomRejected("invalid_request", "The tenant identifier is invalid.");
        }

        var scoped = string.Concat(TenantPrefix, tenant.Id, ":", room);
        if (!RoomValidation.IsValidRoomName(scoped))
        {
            return new ScopedRoomRejected("invalid_request", "The room name exceeds the maximum length for a tenant-scoped room.");
        }

        return new ScopedRoom(scoped);
    }

    public static string Unscope(AppManifest manifest, AppTenant? tenant, string scopedRoom)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrEmpty(scopedRoom) || !IsTenancyRequired(manifest) || tenant is null || string.IsNullOrEmpty(tenant.Id))
        {
            return scopedRoom;
        }

        var prefix = string.Concat(TenantPrefix, tenant.Id, ":");
        return scopedRoom.StartsWith(prefix, StringComparison.Ordinal)
            ? scopedRoom[prefix.Length..]
            : scopedRoom;
    }
}

public sealed class RealtimeModule(AppRooms rooms, AppCachePurgeCall? cachePurge = null) : IAppHostModule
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

        if (string.Equals(request.Op, "purgeCache", StringComparison.Ordinal))
        {
            return ValueTask.FromResult(cachePurge is null
                ? (HostCallResult)HostFailure.Unavailable("Cache purge is not enabled.")
                : cachePurge.Handle(invocation, request));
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

        var scoped = AppRoomScope.Resolve(invocation.Manifest, invocation.Tenant, room) switch
        {
            ScopedRoom resolved => (Room: (string?)resolved.Room, Failure: (HostFailure?)null),
            ScopedRoomRejected rejected => (null, rejected.Code == "forbidden"
                ? HostFailure.Forbidden(rejected.Message)
                : HostFailure.Invalid(rejected.Message)),
        };
        if (scoped.Failure is { } scopeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(scopeFailure);
        }

        var data = request.Meta.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Undefined
            ? dataElement
            : default;

        var message = new AppRoomMessage(scoped.Room!, eventName, data, request.Body, Binary: false);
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
