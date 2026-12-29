using System.Net.WebSockets;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Rooms;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

internal sealed partial class AppSocketConnection
{
    public void EnqueueOutbound(ReadOnlyMemory<byte> payload, bool binary)
    {
        var shouldStart = false;
        var overflow = false;
        lock (_outboundGate)
        {
            if (_outboundCloseRequested || Volatile.Read(ref _closing))
            {
                return;
            }

            _outboundQueue ??= new Queue<OutboundItem>();
            if (_outboundQueue.Count >= _options.OutboundQueueCapacity
                || _outboundBytes + payload.Length > _options.OutboundQueueMaxBytes)
            {
                overflow = true;
            }
            else
            {
                _outboundQueue.Enqueue(new OutboundItem(payload, binary));
                _outboundBytes += payload.Length;
                if (_socket is not null && !_outboundRunning)
                {
                    _outboundRunning = true;
                    shouldStart = true;
                }
            }
        }

        if (overflow)
        {
            _metrics.SlowReceiverClosed();
            InitiateClose(WebSocketCloseStatus.PolicyViolation, "Slow receiver.", flushPending: false);
            return;
        }

        if (shouldStart)
        {
            StartOutboundTask();
        }
    }

    private void KickOutboundIfPending()
    {
        var shouldStart = false;
        lock (_outboundGate)
        {
            if (!_outboundRunning && ((_outboundQueue is { Count: > 0 }) || _outboundCloseRequested))
            {
                _outboundRunning = true;
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            StartOutboundTask();
        }
    }

    private void StartOutboundTask()
    {
        var task = Task.Run(DrainOutboundLoopAsync, CancellationToken.None);
        lock (_outboundGate)
        {
            _outboundTask = task;
        }
    }

    private void RequestOutboundClose(WebSocketCloseStatus status, string reason, bool flushPending)
    {
        var shouldStart = false;
        lock (_outboundGate)
        {
            if (_outboundCloseRequested)
            {
                return;
            }

            if (!flushPending && _outboundQueue is not null)
            {
                _outboundQueue.Clear();
                _outboundBytes = 0;
            }

            _outboundCloseRequested = true;
            _outboundCloseStatus = status;
            _outboundCloseReason = reason;
            if (_socket is not null && !_outboundRunning)
            {
                _outboundRunning = true;
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            StartOutboundTask();
        }
    }

    private async Task DrainOutboundLoopAsync()
    {
        var socket = _socket;
        if (socket is null)
        {
            lock (_outboundGate)
            {
                _outboundRunning = false;
            }

            return;
        }

        try
        {
            while (true)
            {
                OutboundItem? nextItem = null;
                var sendClose = false;
                var closeStatus = WebSocketCloseStatus.NormalClosure;
                var closeReason = string.Empty;

                lock (_outboundGate)
                {
                    if (_outboundQueue is { Count: > 0 })
                    {
                        nextItem = _outboundQueue.Dequeue();
                        _outboundBytes -= nextItem.Value.Payload.Length;
                    }
                    else if (_outboundCloseRequested && !_outboundCloseSent)
                    {
                        _outboundCloseSent = true;
                        sendClose = true;
                        closeStatus = _outboundCloseStatus;
                        closeReason = _outboundCloseReason;
                    }
                    else
                    {
                        _outboundRunning = false;
                        return;
                    }
                }

                if (nextItem is { } item)
                {
                    if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                    {
                        ClearOutboundLocked();
                        continue;
                    }

                    using var timeout = new CancellationTokenSource(_options.OutboundSendTimeout, _time);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(_sendCts.Token, timeout.Token);
                    try
                    {
                        var messageType = item.Binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
                        await socket.SendAsync(item.Payload, messageType, endOfMessage: true, linked.Token).ConfigureAwait(false);
                        _metrics.OutboundMessage();
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested && !_sendCts.IsCancellationRequested)
                    {
                        _metrics.SlowReceiverClosed();
                        RecordCloseCodeIfUnset((int)WebSocketCloseStatus.PolicyViolation);
                        AbortSocket();
                        return;
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                    {
                        RecordCloseCodeIfUnset(1006);
                        AbortSocket();
                        return;
                    }
                }
                else if (sendClose)
                {
                    if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        var closeBudget = ComputeCloseBudget(_options.SlowCloseTimeout);
                        using var timeout = new CancellationTokenSource(closeBudget, _time);
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_sendCts.Token, timeout.Token);
                        try
                        {
                            await socket.CloseOutputAsync(closeStatus, closeReason, linked.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                        {
                            AbortSocket();
                            return;
                        }
                    }

                    ArmCloseReplyDeadline();
                    return;
                }
            }
        }
        finally
        {
            lock (_outboundGate)
            {
                _outboundRunning = false;
            }
        }
    }

    private async Task HandleInboundMessageAsync(InboundItem item)
    {
        var roomsSnapshot = SnapshotRooms();
        var meta = AppSocketProtocol.BuildMessageMeta(
            Id,
            roomsSnapshot,
            _state,
            _request.User,
            _request.Tenant,
            item.Binary);
        var body = item.Buffer is null || item.Length == 0
            ? ReadOnlyMemory<byte>.Empty
            : item.Buffer.AsMemory(0, item.Length);

        AppCallResult result;
        try
        {
            result = await _invoker.InvokeCurrentAsync(
                _request.Key,
                AppTrigger.Socket,
                _request.User,
                _request.Tenant,
                new AppCall("on_ws_message", meta, body),
                _receiveCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _metrics.HandlerFailure();
            CaptureSocketError(ex.GetType().Name, ex.Message, "/on_ws_message", ex.StackTrace);
            InitiateClose(WebSocketCloseStatus.InternalServerError, "Application handler failed.", flushPending: false);
            return;
        }

        switch (result)
        {
            case HostingError:
                _metrics.HandlerFailure();
                InitiateClose(WebSocketCloseStatus.InternalServerError, "Application handler failed.", flushPending: false);
                return;

            case AppCallOutput output:
                switch (AppSocketProtocol.ParseActions(output, _request.Manifest, _request.Tenant, _options))
                {
                    case SocketActionsInvalid invalid:
                        _metrics.HandlerFailure();
                        CaptureSocketError("invalid_socket_actions", invalid.Reason, "/on_ws_message");
                        InitiateClose(WebSocketCloseStatus.InternalServerError, "Application returned invalid socket actions.", flushPending: false);
                        return;

                    case SocketActionsParsed parsed:
                        if (parsed.HasState)
                        {
                            _state = parsed.State;
                        }

                        ExecuteActions(parsed.Actions, allowSelfMutations: true);
                        return;
                }

                break;
        }
    }

    private void ExecuteActions(IReadOnlyList<SocketAction> actions, bool allowSelfMutations)
    {
        for (var i = 0; i < actions.Count; i++)
        {
            switch (actions[i])
            {
                case SocketSendAction send:
                    if (string.IsNullOrEmpty(send.Connection) || string.Equals(send.Connection, Id, StringComparison.Ordinal))
                    {
                        if (allowSelfMutations)
                        {
                            EnqueueOutbound(send.Payload, send.Binary);
                        }
                    }
                    else if (_hub.TryGetConnection(_request.Key, send.Connection) is { } target && CanMessageTarget(target))
                    {
                        target.EnqueueOutbound(send.Payload, send.Binary);
                    }

                    break;

                case SocketBroadcastAction broadcast:
                    switch (AppRoomScope.Resolve(_request.Manifest, _request.Tenant, broadcast.Room))
                    {
                        case ScopedRoom resolved:
                            var roomMessage = new AppRoomMessage(
                                resolved.Room,
                                AppSocketProtocol.BroadcastEventName,
                                default,
                                broadcast.Payload,
                                broadcast.Binary);
                            _ = _rooms.TryPublish(
                                _request.Key,
                                roomMessage,
                                except: broadcast.ExceptSelf ? this : null);
                            break;
                        case ScopedRoomRejected:
                            break;
                    }

                    break;

                case SocketJoinAction join:
                    if (allowSelfMutations)
                    {
                        _ = TryJoinRoom(join.Room);
                    }

                    break;

                case SocketLeaveAction leave:
                    if (allowSelfMutations)
                    {
                        LeaveRoom(leave.Room);
                    }

                    break;

                case SocketCloseAction close:
                    if (allowSelfMutations)
                    {
                        InitiateClose((WebSocketCloseStatus)close.Code, close.Reason, flushPending: true);
                        return;
                    }

                    break;
            }
        }
    }

    private async Task InvokeCloseHandlerAsync(IReadOnlyList<string> finalRooms)
    {
        var code = Volatile.Read(ref _closeCode);
        if (code == 0)
        {
            code = (int)WebSocketCloseStatus.NormalClosure;
        }

        var budget = ComputeCloseBudget(_options.CloseHandlerTimeout);
        if (budget <= TimeSpan.Zero)
        {
            return;
        }

        var meta = AppSocketProtocol.BuildCloseMeta(Id, finalRooms, _state, code);
        using var cts = new CancellationTokenSource(budget, _time);
        try
        {
            var result = await _invoker.InvokeCurrentAsync(
                _request.Key,
                AppTrigger.Socket,
                _request.User,
                _request.Tenant,
                new AppCall("on_ws_close", meta),
                cts.Token).ConfigureAwait(false);

            switch (result)
            {
                case AppCallOutput output:
                    switch (AppSocketProtocol.ParseActions(output, _request.Manifest, _request.Tenant, _options))
                    {
                        case SocketActionsParsed parsed:
                            ExecuteActions(parsed.Actions, allowSelfMutations: false);
                            break;
                        case SocketActionsInvalid invalid:
                            _metrics.HandlerFailure();
                            CaptureSocketError("invalid_socket_actions", invalid.Reason, "/on_ws_close");
                            break;
                    }

                    break;
                case HostingError:
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _metrics.HandlerFailure();
            CaptureSocketError(ex.GetType().Name, ex.Message, "/on_ws_close", ex.StackTrace);
        }
    }

    private void CaptureSocketError(string errorCode, string message, string routePath, string? stack = null)
    {
        if (_errorSink is null)
        {
            return;
        }

        _errorSink.Capture(new Observe.Errors.ErrorCapture(
            Key: _request.Key,
            Version: _request.Release.Release.Version,
            Trigger: AppTrigger.Socket,
            Type: string.IsNullOrEmpty(errorCode) ? "socket_failed" : errorCode,
            Message: message,
            Stack: stack,
            Source: Observe.Errors.ErrorSource.Auto,
            Level: Observe.Errors.ErrorLevel.Error,
            Method: "SOCKET",
            RoutePath: routePath,
            Status: StatusCodes.Status502BadGateway,
            ErrorCode: errorCode,
            TenantId: _request.Tenant?.Id,
            UserId: _request.User?.Id,
            RequestId: AppEdgeHeaders.EnsureRequestId(_request.Http),
            TraceId: AppEdgeHeaders.ResolveTraceId(_request.Http),
            ErrorsEnabled: _request.Manifest.Observability?.Errors ?? true));
    }

    private bool TryJoinRoom(string room)
    {
        lock (_roomsGate)
        {
            if (_roomSubscriptions is not null)
            {
                if (_roomSubscriptions.ContainsKey(room))
                {
                    return true;
                }

                if (_roomSubscriptions.Count >= _options.MaxRoomsPerConnection)
                {
                    return false;
                }
            }
        }

        string? scopedRoom = null;
        switch (AppRoomScope.Resolve(_request.Manifest, _request.Tenant, room))
        {
            case ScopedRoom resolved:
                scopedRoom = resolved.Room;
                break;
            case ScopedRoomRejected:
                return false;
        }

        if (scopedRoom is null)
        {
            return false;
        }

        IDisposable? subscription = null;
        switch (_rooms.TryJoin(_request.Key, scopedRoom, this))
        {
            case RoomJoined joined:
                subscription = joined.Subscription;
                break;
            case RoomJoinRejected:
                return false;
        }

        if (subscription is null)
        {
            return false;
        }

        var shouldDispose = false;
        lock (_roomsGate)
        {
            if (Volatile.Read(ref _closing))
            {
                shouldDispose = true;
            }
            else
            {
                _roomSubscriptions ??= new Dictionary<string, IDisposable>(StringComparer.Ordinal);
                if (_roomSubscriptions.ContainsKey(room) || _roomSubscriptions.Count >= _options.MaxRoomsPerConnection)
                {
                    shouldDispose = true;
                }
                else
                {
                    _roomSubscriptions.Add(room, subscription);
                }
            }
        }

        if (shouldDispose)
        {
            subscription.Dispose();
            return false;
        }

        return true;
    }

    private void LeaveRoom(string room)
    {
        IDisposable? subscription = null;
        lock (_roomsGate)
        {
            if (_roomSubscriptions is not null && _roomSubscriptions.Remove(room, out subscription) && _roomSubscriptions.Count == 0)
            {
                _roomSubscriptions = null;
            }
        }

        subscription?.Dispose();
    }

    public void LeaveAllRooms()
    {
        List<IDisposable>? toDispose = null;
        lock (_roomsGate)
        {
            if (_roomSubscriptions is { Count: > 0 })
            {
                toDispose = [.. _roomSubscriptions.Values];
                _roomSubscriptions.Clear();
                _roomSubscriptions = null;
            }
        }

        if (toDispose is not null)
        {
            for (var i = 0; i < toDispose.Count; i++)
            {
                toDispose[i].Dispose();
            }
        }
    }

    private string[] SnapshotRooms()
    {
        lock (_roomsGate)
        {
            if (_roomSubscriptions is null || _roomSubscriptions.Count == 0)
            {
                return [];
            }

            var result = new string[_roomSubscriptions.Count];
            var i = 0;
            foreach (var room in _roomSubscriptions.Keys)
            {
                result[i++] = room;
            }

            return result;
        }
    }

    private void ClearOutboundLocked()
    {
        lock (_outboundGate)
        {
            _outboundQueue?.Clear();
            _outboundBytes = 0;
        }
    }
}
