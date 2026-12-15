using System.Net.WebSockets;

namespace TerraScale.Server.Features.Channels;

public sealed partial class ChannelConnection
{
    public async Task RunAsync(CancellationToken requestAborted)
    {
        using var shutdown = _hub.Stopping.Register(
            static state => ((ChannelConnection)state!).Terminate(new ChannelCloseReason(WebSocketCloseStatus.EndpointUnavailable, "server_shutting_down", "The server is shutting down.")),
            this);
        using var aborted = requestAborted.Register(
            static state =>
            {
                var conn = (ChannelConnection)state!;
                conn.Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "The connection closed."));
                conn.AbortTransport();
            },
            this);
        if (_stream is not null && _config.KeepAliveInterval > TimeSpan.Zero && _config.KeepAliveInterval != Timeout.InfiniteTimeSpan)
        {
            _keepAliveTimer = _time.CreateTimer(static state => ((ChannelConnection)state!).OnKeepAliveTick(), this, _config.KeepAliveInterval, Timeout.InfiniteTimeSpan);
        }

        var reader = ReadLoopAsync(requestAborted);
        var writer = WriteLoopAsync(requestAborted);
        var reauth = ReauthorizeLoopAsync(_cts.Token);
        try
        {
            await Task.WhenAny(reader, writer).ConfigureAwait(false);
            if (!reader.IsCompleted && await Task.WhenAny(reader, Task.Delay(_config.CloseTimeout, _time, requestAborted)).ConfigureAwait(false) != reader)
            {
                AbortTransport();
            }

            await reader.ConfigureAwait(false);
        }
        finally
        {
            _keepAliveTimer?.Dispose();
            _keepAliveTimer = null;
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed."));
            foreach (var channel in _channels.Keys) { _hub.Unsubscribe(this, channel); }
            _channels.Clear();
            _lastTopic = null;
            if (await Task.WhenAny(writer, Task.Delay(_config.CloseTimeout, _time, CancellationToken.None)).ConfigureAwait(false) != writer)
            {
                AbortTransport();
            }

            await writer.ConfigureAwait(false);
            await _cts.CancelAsync().ConfigureAwait(false);
            await reauth.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _keepAliveTimer?.Dispose();
        _cts.Dispose();
    }

    private void AbortTransport()
    {
        if (_socket is not null) { _socket.Abort(); }
        else { _abort?.Invoke(); }
    }

    private void OnKeepAliveTick()
    {
        if (Volatile.Read(ref _close) is not null) { return; }
        var hasTimeout = _config.KeepAliveTimeout > TimeSpan.Zero && _config.KeepAliveTimeout != Timeout.InfiniteTimeSpan;
        if (hasTimeout && Interlocked.CompareExchange(ref _awaitingPong, 1, 0) == 1)
        {
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.EndpointUnavailable, "keepalive_timeout", "Keep-alive timeout."));
            AbortTransport();
            return;
        }

        var ping = new OutboundFrame(ChannelWebSocketWire.PingFrame, 0, ChannelWebSocketWire.PingFrame.Length, -1);
        _outbound.TryEnqueue(in ping, deferSignal: false, out _, out _);
        _keepAliveTimer?.Change(hasTimeout ? _config.KeepAliveTimeout : _config.KeepAliveInterval, Timeout.InfiniteTimeSpan);
    }

    private void OnPongReceived()
    {
        if (Interlocked.Exchange(ref _awaitingPong, 0) == 1)
        {
            _keepAliveTimer?.Change(_config.KeepAliveInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task ReauthorizeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(_config.ReauthorizeInterval);
                try { await _reauthSignal.Reader.ReadAsync(wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                if (await _reauthorize(cancellationToken).ConfigureAwait(false) is { } denied)
                {
                    var err = OutboundFrame.CreatePreFramed(ChannelHub.ErrorFrame(string.Empty, denied.Code, denied.Message));
                    _outbound.TryEnqueue(in err, deferSignal: false, out _, out _);
                    Terminate(denied);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LogConnectionFailed(_logger, ex); }
    }

    private async Task CloseStreamAsync(Stream stream)
    {
        var reason = Volatile.Read(ref _close) ?? new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed.");
        if (reason.Code == SlowConsumer) { return; }
        var closeBuf = new byte[127];
        var len = ChannelWebSocketWire.WriteCloseFrame(closeBuf, (ushort)reason.Status, reason.Code);
        using var timeout = new CancellationTokenSource(_config.CloseTimeout, _time);
        try { await stream.WriteAsync(closeBuf.AsMemory(0, len), timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { AbortTransport(); }
    }

    private async Task CloseSocketAsync(WebSocket socket)
    {
        var reason = Volatile.Read(ref _close) ?? new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed.");
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) { return; }
        using var timeout = new CancellationTokenSource(_config.CloseTimeout, _time);
        try { await socket.CloseOutputAsync(reason.Status, reason.Code, timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { socket.Abort(); }
    }
}
