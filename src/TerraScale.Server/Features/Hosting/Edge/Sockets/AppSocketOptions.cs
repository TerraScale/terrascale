using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

public sealed record AppSocketOptions
{
    public const int DefaultMaxConnectionsPerServer = 10_000;
    public const int DefaultMaxConnectionsPerApp = 2_500;
    public const int DefaultMaxConnectionsPerUser = 100;
    public const int DefaultMaxConnectionsPerAddress = 250;
    public const int DefaultMaxRoomsPerConnection = 64;
    public const int DefaultMaxActionsPerCall = 256;
    public const int DefaultInboundQueueCapacity = 32;
    public const int DefaultInboundQueueMaxBytes = 256 * 1024;
    public const int DefaultOutboundQueueCapacity = 64;
    public const int DefaultOutboundQueueMaxBytes = 512 * 1024;
    public const int DefaultMaxInboundMessagesPerSecond = 60;
    public const int DefaultMaxInboundMessageBurst = 120;

    public int MaxConnectionsPerServer { get; init; } = DefaultMaxConnectionsPerServer;
    public int MaxConnectionsPerApp { get; init; } = DefaultMaxConnectionsPerApp;
    public int MaxConnectionsPerUser { get; init; } = DefaultMaxConnectionsPerUser;
    public int MaxConnectionsPerAddress { get; init; } = DefaultMaxConnectionsPerAddress;
    public int MaxRoomsPerConnection { get; init; } = DefaultMaxRoomsPerConnection;
    public int MaxActionsPerCall { get; init; } = DefaultMaxActionsPerCall;
    public int MaxMessageBytes { get; init; } = AppPlatformLimits.MaxSocketMessageBytes;
    public int MaxStateBytes { get; init; } = AppPlatformLimits.MaxStateBytes;
    public int InboundQueueCapacity { get; init; } = DefaultInboundQueueCapacity;
    public int InboundQueueMaxBytes { get; init; } = DefaultInboundQueueMaxBytes;
    public int OutboundQueueCapacity { get; init; } = DefaultOutboundQueueCapacity;
    public int OutboundQueueMaxBytes { get; init; } = DefaultOutboundQueueMaxBytes;
    public int MaxInboundMessagesPerSecond { get; init; } = DefaultMaxInboundMessagesPerSecond;
    public int MaxInboundMessageBurst { get; init; } = DefaultMaxInboundMessageBurst;
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(25);
    public TimeSpan PongTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan RecheckInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan RecheckTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan OutboundSendTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan SlowCloseTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan CloseHandlerTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ShutdownDrainBudget { get; init; } = TimeSpan.FromSeconds(6);
    public int MaxConcurrentRechecks { get; init; } = 32;
}

public sealed record AppSocketMetricsSnapshot(
    int ActiveConnections,
    long Accepted,
    long OriginRejected,
    long ConnectRefused,
    long RejectedByServerLimit,
    long RejectedByAppLimit,
    long RejectedByUserLimit,
    long RejectedByAddressLimit,
    long RejectedByShutdown,
    long InboundMessages,
    long OutboundMessages,
    long RateLimited,
    long SlowReceiverClosed,
    long MessageTooBigClosed,
    long MalformedFrameClosed,
    long RecheckDeniedClosed,
    long DrainedClosed,
    long HandlerFailures);

public sealed class AppSocketMetrics
{
    private int _activeConnections;
    private long _accepted;
    private long _originRejected;
    private long _connectRefused;
    private long _rejectedByServerLimit;
    private long _rejectedByAppLimit;
    private long _rejectedByUserLimit;
    private long _rejectedByAddressLimit;
    private long _rejectedByShutdown;
    private long _inboundMessages;
    private long _outboundMessages;
    private long _rateLimited;
    private long _slowReceiverClosed;
    private long _messageTooBigClosed;
    private long _malformedFrameClosed;
    private long _recheckDeniedClosed;
    private long _drainedClosed;
    private long _handlerFailures;

    public int ActiveConnections => Volatile.Read(ref _activeConnections);

    public void ConnectionOpened()
    {
        Interlocked.Increment(ref _activeConnections);
        Interlocked.Increment(ref _accepted);
    }

    public void ConnectionClosed() => Interlocked.Decrement(ref _activeConnections);
    public void OriginRejected() => Interlocked.Increment(ref _originRejected);
    public void ConnectRefused() => Interlocked.Increment(ref _connectRefused);
    public void InboundMessage() => Interlocked.Increment(ref _inboundMessages);
    public void OutboundMessage() => Interlocked.Increment(ref _outboundMessages);
    public void RateLimited() => Interlocked.Increment(ref _rateLimited);
    public void SlowReceiverClosed() => Interlocked.Increment(ref _slowReceiverClosed);
    public void MessageTooBigClosed() => Interlocked.Increment(ref _messageTooBigClosed);
    public void MalformedFrameClosed() => Interlocked.Increment(ref _malformedFrameClosed);
    public void RecheckDeniedClosed() => Interlocked.Increment(ref _recheckDeniedClosed);
    public void DrainedClosed() => Interlocked.Increment(ref _drainedClosed);
    public void HandlerFailure() => Interlocked.Increment(ref _handlerFailures);

    internal void LimitRejected(SocketLimitScope scope)
    {
        switch (scope)
        {
            case SocketLimitScope.ShuttingDown:
                Interlocked.Increment(ref _rejectedByShutdown);
                break;
            case SocketLimitScope.Server:
                Interlocked.Increment(ref _rejectedByServerLimit);
                break;
            case SocketLimitScope.App:
                Interlocked.Increment(ref _rejectedByAppLimit);
                break;
            case SocketLimitScope.User:
                Interlocked.Increment(ref _rejectedByUserLimit);
                break;
            case SocketLimitScope.Address:
                Interlocked.Increment(ref _rejectedByAddressLimit);
                break;
        }
    }

    public AppSocketMetricsSnapshot Snapshot() => new(
        Volatile.Read(ref _activeConnections),
        Interlocked.Read(ref _accepted),
        Interlocked.Read(ref _originRejected),
        Interlocked.Read(ref _connectRefused),
        Interlocked.Read(ref _rejectedByServerLimit),
        Interlocked.Read(ref _rejectedByAppLimit),
        Interlocked.Read(ref _rejectedByUserLimit),
        Interlocked.Read(ref _rejectedByAddressLimit),
        Interlocked.Read(ref _rejectedByShutdown),
        Interlocked.Read(ref _inboundMessages),
        Interlocked.Read(ref _outboundMessages),
        Interlocked.Read(ref _rateLimited),
        Interlocked.Read(ref _slowReceiverClosed),
        Interlocked.Read(ref _messageTooBigClosed),
        Interlocked.Read(ref _malformedFrameClosed),
        Interlocked.Read(ref _recheckDeniedClosed),
        Interlocked.Read(ref _drainedClosed),
        Interlocked.Read(ref _handlerFailures));
}

internal enum SocketLimitScope
{
    ShuttingDown,
    Server,
    App,
    User,
    Address,
}

internal readonly record struct SocketLeaseGranted(AppSocketLease Lease);
internal readonly record struct SocketLeaseRejected(SocketLimitScope Scope, int Limit);
internal readonly union SocketAdmissionOutcome(SocketLeaseGranted, SocketLeaseRejected);

internal readonly record struct OriginCheckAllowed;
internal readonly record struct OriginCheckRejected(string Reason);
internal readonly union OriginCheckOutcome(OriginCheckAllowed, OriginCheckRejected);

internal sealed record SocketDirectiveAccepted(
    IReadOnlyList<string> Rooms,
    byte[]? State,
    string? SubProtocol);
internal readonly record struct SocketDirectivePassThrough;
internal readonly record struct SocketDirectiveInvalid(string Reason);
internal readonly union SocketDirectiveOutcome(SocketDirectiveAccepted, SocketDirectivePassThrough, SocketDirectiveInvalid);

internal readonly record struct SocketSendAction(string? Connection, ReadOnlyMemory<byte> Payload, bool Binary);
internal readonly record struct SocketBroadcastAction(string Room, bool ExceptSelf, ReadOnlyMemory<byte> Payload, bool Binary);
internal readonly record struct SocketJoinAction(string Room);
internal readonly record struct SocketLeaveAction(string Room);
internal readonly record struct SocketCloseAction(int Code, string Reason);
internal readonly union SocketAction(
    SocketSendAction,
    SocketBroadcastAction,
    SocketJoinAction,
    SocketLeaveAction,
    SocketCloseAction);

internal sealed record SocketActionsParsed(
    IReadOnlyList<SocketAction> Actions,
    bool HasState,
    byte[]? State);
internal readonly record struct SocketActionsInvalid(string Reason);
internal readonly union SocketActionsOutcome(SocketActionsParsed, SocketActionsInvalid);

internal readonly record struct FormattedRoomFrame(ReadOnlyMemory<byte> Payload, bool Binary);
internal readonly record struct RoomFrameSkipped;
internal readonly union RoomFrameOutcome(FormattedRoomFrame, RoomFrameSkipped);
