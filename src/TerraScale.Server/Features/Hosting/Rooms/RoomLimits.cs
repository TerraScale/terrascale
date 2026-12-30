using System.Buffers;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed record RoomOptions
{
    public const int DefaultMaxRoomsPerApp = 1_000;
    public const int DefaultMaxListenersPerRoom = 10_000;
    public const int DefaultMaxMessagesPerSecondPerApp = 1_000;
    public const int DefaultListenerQueueCapacity = 64;
    public const int DefaultMaxRateLimitApps = 10_000;
    public const int DefaultMaxEventNameLength = 128;
    public const int DefaultPeerQueueCapacity = 256;
    public const int DefaultPeerBatchSize = 32;
    public const int DefaultMaxBatchBytes = 1024 * 1024;
    public const int DefaultMaxInboundBodyBytes = 1_536 * 1024;
    public const int DefaultMaxInboundMessages = 64;
    public const int DefaultMaxInboundInterestRooms = 2_048;
    public const int DefaultMaxPendingInterestEntries = 10_000;
    public const int DefaultMaxInterestAppsPerPeer = 10_000;
    public const int DefaultMaxInterestRoomsPerPeer = 50_000;

    public int MaxRoomsPerApp { get; init; } = DefaultMaxRoomsPerApp;
    public int MaxListenersPerRoom { get; init; } = DefaultMaxListenersPerRoom;
    public int MaxMessagesPerSecondPerApp { get; init; } = DefaultMaxMessagesPerSecondPerApp;
    public int MaxMessageBytes { get; init; } = AppPlatformLimits.MaxSocketMessageBytes;
    public int MaxEventNameLength { get; init; } = DefaultMaxEventNameLength;
    public int ListenerQueueCapacity { get; init; } = DefaultListenerQueueCapacity;
    public int MaxRateLimitApps { get; init; } = DefaultMaxRateLimitApps;
    public int PeerQueueCapacity { get; init; } = DefaultPeerQueueCapacity;
    public int PeerBatchSize { get; init; } = DefaultPeerBatchSize;
    public int MaxBatchBytes { get; init; } = DefaultMaxBatchBytes;
    public TimeSpan PeerBatchDelay { get; init; } = TimeSpan.FromMilliseconds(10);
    public TimeSpan PeerRequestTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan PeerConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(1000);
    public TimeSpan DeadPeerBackoffInitial { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan DeadPeerBackoffMax { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan InterestFlushDelay { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan InterestSyncInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan InterestLeaseDuration { get; init; } = TimeSpan.FromSeconds(45);
    public int MaxInboundBodyBytes { get; init; } = DefaultMaxInboundBodyBytes;
    public int MaxInboundMessages { get; init; } = DefaultMaxInboundMessages;
    public int MaxInboundInterestRooms { get; init; } = DefaultMaxInboundInterestRooms;
    public int MaxPendingInterestEntries { get; init; } = DefaultMaxPendingInterestEntries;
    public int MaxInterestAppsPerPeer { get; init; } = DefaultMaxInterestAppsPerPeer;
    public int MaxInterestRoomsPerPeer { get; init; } = DefaultMaxInterestRoomsPerPeer;
    public TimeSpan KnownAppCacheLifetime { get; init; } = TimeSpan.FromSeconds(10);
    public int MaxKnownAppCacheEntries { get; init; } = 4_096;
}

public enum RoomRejectReason
{
    InvalidApp,
    InvalidRoom,
    InvalidEvent,
    MessageTooLarge,
    RoomLimitReached,
    ListenerLimitReached,
    RateLimited,
    Disposed,
}

public readonly record struct RoomJoined(IDisposable Subscription);
public readonly record struct RoomJoinRejected(RoomRejectReason Reason, string Message);
public readonly union RoomJoinOutcome(RoomJoined, RoomJoinRejected);

public readonly record struct RoomPublished(int LocalListeners);
public readonly record struct RoomPublishRejected(RoomRejectReason Reason, string Message);
public readonly union RoomPublishOutcome(RoomPublished, RoomPublishRejected);

public readonly record struct RoomTopic(AppKey Key, string Room);

public sealed record RoomMetricsSnapshot(
    long LocalPublished,
    long LocalDelivered,
    long LocalListenerDroppedOldest,
    long LocalListenerErrors,
    long LocalJoinRejected,
    long LocalDroppedByLimit,
    long LocalDroppedByRate,
    long RemoteReceived,
    long RemoteDelivered,
    long RemoteIgnoredUnknownApp,
    long RemoteIgnoredLoop,
    long RemoteRejectedInvalid,
    long RelayEnqueued,
    long RelayDroppedOldest,
    long RelayBatchesSent,
    long RelayMessagesSent,
    long RelaySendFailures,
    long InterestDeltasSent,
    long InterestSnapshotsSent,
    long InterestUpdatesReceived,
    long InterestDroppedOldest);

public sealed class RoomMetrics
{
    private long _localPublished;
    private long _localDelivered;
    private long _localListenerDroppedOldest;
    private long _localListenerErrors;
    private long _localJoinRejected;
    private long _localDroppedByLimit;
    private long _localDroppedByRate;
    private long _remoteReceived;
    private long _remoteDelivered;
    private long _remoteIgnoredUnknownApp;
    private long _remoteIgnoredLoop;
    private long _remoteRejectedInvalid;
    private long _relayEnqueued;
    private long _relayDroppedOldest;
    private long _relayBatchesSent;
    private long _relayMessagesSent;
    private long _relaySendFailures;
    private long _interestDeltasSent;
    private long _interestSnapshotsSent;
    private long _interestUpdatesReceived;
    private long _interestDroppedOldest;

    public void LocalPublished() => Interlocked.Increment(ref _localPublished);
    public void LocalDelivered() => Interlocked.Increment(ref _localDelivered);
    public void LocalListenerDroppedOldest() => Interlocked.Increment(ref _localListenerDroppedOldest);
    public void LocalListenerErrors() => Interlocked.Increment(ref _localListenerErrors);
    public void LocalJoinRejected() => Interlocked.Increment(ref _localJoinRejected);
    public void LocalDroppedByLimit() => Interlocked.Increment(ref _localDroppedByLimit);
    public void LocalDroppedByRate() => Interlocked.Increment(ref _localDroppedByRate);
    public void RemoteReceived() => Interlocked.Increment(ref _remoteReceived);
    public void RemoteDelivered() => Interlocked.Increment(ref _remoteDelivered);
    public void RemoteIgnoredUnknownApp() => Interlocked.Increment(ref _remoteIgnoredUnknownApp);
    public void RemoteIgnoredLoop() => Interlocked.Increment(ref _remoteIgnoredLoop);
    public void RemoteRejectedInvalid() => Interlocked.Increment(ref _remoteRejectedInvalid);
    public void RelayEnqueued() => Interlocked.Increment(ref _relayEnqueued);
    public void RelayDroppedOldest() => Interlocked.Increment(ref _relayDroppedOldest);
    public void RelayBatchesSent() => Interlocked.Increment(ref _relayBatchesSent);
    public void RelayMessagesSent(int count) => Interlocked.Add(ref _relayMessagesSent, count);
    public void RelaySendFailures() => Interlocked.Increment(ref _relaySendFailures);
    public void InterestDeltasSent() => Interlocked.Increment(ref _interestDeltasSent);
    public void InterestSnapshotsSent() => Interlocked.Increment(ref _interestSnapshotsSent);
    public void InterestUpdatesReceived() => Interlocked.Increment(ref _interestUpdatesReceived);
    public void InterestDroppedOldest() => Interlocked.Increment(ref _interestDroppedOldest);

    public RoomMetricsSnapshot Snapshot() => new(
        Interlocked.Read(ref _localPublished),
        Interlocked.Read(ref _localDelivered),
        Interlocked.Read(ref _localListenerDroppedOldest),
        Interlocked.Read(ref _localListenerErrors),
        Interlocked.Read(ref _localJoinRejected),
        Interlocked.Read(ref _localDroppedByLimit),
        Interlocked.Read(ref _localDroppedByRate),
        Interlocked.Read(ref _remoteReceived),
        Interlocked.Read(ref _remoteDelivered),
        Interlocked.Read(ref _remoteIgnoredUnknownApp),
        Interlocked.Read(ref _remoteIgnoredLoop),
        Interlocked.Read(ref _remoteRejectedInvalid),
        Interlocked.Read(ref _relayEnqueued),
        Interlocked.Read(ref _relayDroppedOldest),
        Interlocked.Read(ref _relayBatchesSent),
        Interlocked.Read(ref _relayMessagesSent),
        Interlocked.Read(ref _relaySendFailures),
        Interlocked.Read(ref _interestDeltasSent),
        Interlocked.Read(ref _interestSnapshotsSent),
        Interlocked.Read(ref _interestUpdatesReceived),
        Interlocked.Read(ref _interestDroppedOldest));
}

internal static class RoomValidation
{
    public const int MaxRoomNameLength = 128;

    private static readonly SearchValues<char> RoomNameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_.:-");

    public static bool IsValidRoomName(string? room) =>
        room is { Length: >= 1 and <= MaxRoomNameLength }
        && !room.AsSpan().ContainsAnyExcept(RoomNameChars);

    public static bool IsValidEventName(string? name, int maxLength)
    {
        if (name is null || name.Length == 0 || name.Length > maxLength)
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidAppKey(AppKey? key) =>
        key is not null
        && Identifiers.IsValidDocumentId(key.ProjectId)
        && AppOrigins.IsValidName(key.Name);

    public static int MeasureMessageBytes(JsonElement data, ReadOnlyMemory<byte> body, int maxBytes)
    {
        var total = body.Length;
        if (total > maxBytes)
        {
            return total;
        }

        if (data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return total;
        }

        var writer = new CountingBufferWriter(maxBytes - total);
        using var json = new Utf8JsonWriter(writer);
        data.WriteTo(json);
        json.Flush();
        return writer.Exceeded ? maxBytes + 1 : total + writer.Count;
    }

    public static int EstimateWireBytes(RoomRelayMessage message)
    {
        var bodyBytes = message.Body is { Length: > 0 } body ? ((body.Length + 2) / 3) * 4 : 0;
        var dataBytes = message.Data is not { } data || data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? 0
            : MeasureJsonCap(data, AppPlatformLimits.MaxSocketMessageBytes + 1);
        return 128 + message.ProjectId.Length + message.App.Length + message.Room.Length + message.Event.Length + bodyBytes + dataBytes;
    }

    private static int MeasureJsonCap(JsonElement data, int maxBytes)
    {
        var writer = new CountingBufferWriter(maxBytes);
        using var json = new Utf8JsonWriter(writer);
        data.WriteTo(json);
        json.Flush();
        return writer.Count;
    }

    private sealed class CountingBufferWriter(int limit) : IBufferWriter<byte>
    {
        private byte[] _scratch = [];
        public int Count { get; private set; }
        public bool Exceeded { get; private set; }

        public void Advance(int count)
        {
            Count += count;
            if (Count > limit)
            {
                Exceeded = true;
            }
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            var size = Math.Max(sizeHint, 256);
            if (_scratch.Length < size)
            {
                _scratch = new byte[size];
            }

            return _scratch;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }
}
