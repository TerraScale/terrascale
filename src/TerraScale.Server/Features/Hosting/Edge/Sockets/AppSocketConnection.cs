using System.Buffers;
using System.Net.WebSockets;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Rooms;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

internal sealed partial class AppSocketConnection : IAppRoomListener, IDisposable
{
    private const int InitialReceiveBufferBytes = 4096;

    private readonly AppEdgeRequest _request;
    private readonly IAppEdgeInvoker _invoker;
    private readonly AppRooms _rooms;
    private readonly AppSocketHub _hub;
    private readonly AppSocketOptions _options;
    private readonly AppSocketMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ErrorSink? _errorSink;
    private readonly Lock _roomsGate = new();
    private readonly Lock _inboundGate = new();
    private readonly Lock _outboundGate = new();
    private readonly CancellationTokenSource _receiveCts = new();
    private readonly CancellationTokenSource _sendCts = new();
    private readonly long _recheckIntervalTicks;
    private readonly double _rateRefillPerTick;

    private WebSocket? _socket;
    private byte[]? _state;
    private Dictionary<string, IDisposable>? _roomSubscriptions;
    private Queue<InboundItem>? _inboundQueue;
    private int _inboundBytes;
    private bool _inboundRunning;
    private Task? _inboundTask;
    private TaskCompletionSource? _inboundSpaceWaiter;
    private Queue<OutboundItem>? _outboundQueue;
    private int _outboundBytes;
    private bool _outboundRunning;
    private Task? _outboundTask;
    private bool _outboundCloseRequested;
    private WebSocketCloseStatus _outboundCloseStatus;
    private string _outboundCloseReason = string.Empty;
    private bool _outboundCloseSent;
    private bool _discardInbound;
    private bool _closing;
    private int _closeCode;
    private WebSocketCloseStatus? _peerCloseReply;
    private int _rechecking;
    private long _nextRecheckTimestamp;
    private double _rateTokens;
    private long _rateLastTimestamp;
    private long _drainDeadlineTicks;
    private int _disposed;

    public AppSocketConnection(
        AppEdgeRequest request,
        IAppEdgeInvoker invoker,
        AppRooms rooms,
        AppSocketHub hub,
        TimeProvider timeProvider,
        byte[]? initialState,
        ErrorSink? errorSink = null)
    {
        _request = request;
        _invoker = invoker;
        _rooms = rooms;
        _hub = hub;
        _options = hub.Options;
        _metrics = hub.Metrics;
        _time = timeProvider;
        _errorSink = errorSink;
        _state = initialState;
        Id = Guid.NewGuid().ToString("N");
        var now = _time.GetTimestamp();
        _recheckIntervalTicks = Math.Max(1L, (long)(_options.RecheckInterval.TotalSeconds * _time.TimestampFrequency));
        _nextRecheckTimestamp = now + _recheckIntervalTicks;
        _rateTokens = Math.Max(1, _options.MaxInboundMessageBurst);
        _rateLastTimestamp = now;
        _rateRefillPerTick = Math.Max(1, _options.MaxInboundMessagesPerSecond) / (double)_time.TimestampFrequency;
    }

    public string Id { get; }
    public AppKey AppKey => _request.Key;
    public string? UserId => _request.User?.Id;
    public void RequestRecheck() => Volatile.Write(ref _nextRecheckTimestamp, 0);

    public void Revoke(string reason) => InitiateClose(WebSocketCloseStatus.PolicyViolation, reason, flushPending: false);

    public string? TenantId => _request.Tenant?.Id;
    public bool TenancyRequired => AppRoomScope.IsTenancyRequired(_request.Manifest);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        LeaveAllRooms();
        _receiveCts.Dispose();
        _sendCts.Dispose();
    }

    public bool TryJoinInitialRooms(IReadOnlyList<string> roomNames)
    {
        for (var i = 0; i < roomNames.Count; i++)
        {
            if (!TryJoinRoom(roomNames[i]))
            {
                LeaveAllRooms();
                return false;
            }
        }

        return true;
    }

    public void Receive(AppRoomMessage message)
    {
        if (Volatile.Read(ref _closing))
        {
            return;
        }

        switch (AppSocketProtocol.FormatRoomMessage(message, _options.MaxMessageBytes))
        {
            case FormattedRoomFrame frame:
                EnqueueOutbound(frame.Payload, frame.Binary);
                break;
            case RoomFrameSkipped:
                break;
        }
    }

    public bool IsRecheckDue(long nowTimestamp) =>
        !Volatile.Read(ref _closing)
        && Volatile.Read(ref _rechecking) == 0
        && nowTimestamp >= Volatile.Read(ref _nextRecheckTimestamp);

    public async Task RunRecheckAsync(CancellationToken serverCancellation)
    {
        if (Volatile.Read(ref _closing) || Interlocked.CompareExchange(ref _rechecking, 1, 0) != 0)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(_options.RecheckTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverCancellation, _receiveCts.Token, timeout.Token);
            Volatile.Write(ref _nextRecheckTimestamp, _time.GetTimestamp() + _recheckIntervalTicks);
            var reason = await _invoker.RevocationReasonAsync(_request, linked.Token).ConfigureAwait(false);
            if (reason is not null)
            {
                _metrics.RecheckDeniedClosed();
                Revoke(reason);
            }
        }
        catch (OperationCanceledException)
        {
            if (!serverCancellation.IsCancellationRequested && !Volatile.Read(ref _closing))
            {
                Revoke("validation_timeout");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _metrics.RecheckDeniedClosed();
            InitiateClose(WebSocketCloseStatus.InternalServerError, "Connection validation failed.", flushPending: false);
        }
        finally
        {
            Volatile.Write(ref _rechecking, 0);
        }
    }

    public void InitiateDrain(DateTimeOffset deadline)
    {
        Interlocked.CompareExchange(ref _drainDeadlineTicks, deadline.UtcTicks, 0);
        _metrics.DrainedClosed();
        InitiateClose(WebSocketCloseStatus.EndpointUnavailable, "Server shutting down.", flushPending: false);
    }

    public async Task RunAsync(WebSocket socket, CancellationToken requestAborted)
    {
        _socket = socket;
        using var abortedReg = requestAborted.Register(static state => ((AppSocketConnection)state!).OnRequestAborted(), this);
        KickOutboundIfPending();

        try
        {
            await ReceiveLoopAsync(socket).ConfigureAwait(false);
        }
        finally
        {
            await FinishAsync().ConfigureAwait(false);
        }
    }

    private async Task FinishAsync()
    {
        Task? inbound;
        lock (_inboundGate)
        {
            inbound = _inboundTask;
            _inboundSpaceWaiter?.TrySetResult();
            _inboundSpaceWaiter = null;
        }

        if (inbound is not null && !inbound.IsCompleted)
        {
            var waitBudget = ComputeCloseBudget(_options.CloseHandlerTimeout);
            using var waitCts = new CancellationTokenSource(waitBudget, _time);
            try
            {
                await inbound.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_peerCloseReply is { } replyStatus)
        {
            RequestOutboundClose(replyStatus, string.Empty, flushPending: true);
        }

        Volatile.Write(ref _discardInbound, true);
        Volatile.Write(ref _closing, true);
        _hub.Unregister(this);

        var finalRooms = SnapshotRooms();
        LeaveAllRooms();

        Task? outbound;
        lock (_outboundGate)
        {
            outbound = _outboundTask;
        }

        if (outbound is not null && !outbound.IsCompleted)
        {
            var waitBudget = ComputeCloseBudget(_options.SlowCloseTimeout);
            using var waitCts = new CancellationTokenSource(waitBudget, _time);
            try
            {
                await outbound.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AbortSocket();
            }
        }

        await InvokeCloseHandlerAsync(finalRooms).ConfigureAwait(false);

        lock (_inboundGate)
        {
            DrainUnusedInboundLocked();
        }

        ClearOutboundLocked();
        Dispose();
    }

    private void InitiateClose(WebSocketCloseStatus status, string reason, bool flushPending)
    {
        var normalized = AppSocketProtocol.NormalizeWireCloseCode((int)status);
        RecordCloseCodeIfUnset(normalized);
        Volatile.Write(ref _discardInbound, true);
        Volatile.Write(ref _closing, true);
        lock (_inboundGate)
        {
            _inboundSpaceWaiter?.TrySetResult();
            _inboundSpaceWaiter = null;
        }

        RequestOutboundClose((WebSocketCloseStatus)normalized, AppSocketProtocol.TruncateCloseReason(reason), flushPending);
    }

    private void ArmCloseReplyDeadline()
    {
        var budget = ComputeCloseBudget(_options.SlowCloseTimeout);
        try
        {
            if (budget <= TimeSpan.Zero)
            {
                _receiveCts.Cancel();
            }
            else
            {
                _receiveCts.CancelAfter(budget);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnRequestAborted()
    {
        RecordCloseCodeIfUnset(1006);
        Volatile.Write(ref _discardInbound, true);
        Volatile.Write(ref _closing, true);
        CancelAll();
    }

    private void AbortSocket()
    {
        Volatile.Write(ref _discardInbound, true);
        Volatile.Write(ref _closing, true);
        CancelAll();
        try
        {
            _socket?.Abort();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelReceive()
    {
        try
        {
            _receiveCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelAll()
    {
        CancelReceive();
        try
        {
            _sendCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void RecordCloseCodeIfUnset(int code) => Interlocked.CompareExchange(ref _closeCode, code, 0);

    private TimeSpan ComputeCloseBudget(TimeSpan defaultTimeout)
    {
        var deadlineTicks = Volatile.Read(ref _drainDeadlineTicks);
        if (deadlineTicks == 0)
        {
            return defaultTimeout;
        }

        var remaining = new DateTimeOffset(deadlineTicks, TimeSpan.Zero) - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return TimeSpan.FromMilliseconds(50);
        }

        return remaining < defaultTimeout ? remaining : defaultTimeout;
    }

    private bool CanMessageTarget(AppSocketConnection target)
    {
        if (!TenancyRequired && !target.TenancyRequired)
        {
            return true;
        }

        return TenantId is not null
            && string.Equals(TenantId, target.TenantId, StringComparison.Ordinal);
    }

    private static void ReturnBuffer(ref byte[]? buffer)
    {
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = null;
        }
    }

    private readonly record struct InboundItem(byte[]? Buffer, int Length, bool Binary);
    private readonly record struct OutboundItem(ReadOnlyMemory<byte> Payload, bool Binary);
}
