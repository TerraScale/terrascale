using System.Buffers;
using System.Net.WebSockets;

namespace TerraScale.Server.Features.Channels;

public sealed partial class ChannelConnection
{
    public async Task RunAsync(CancellationToken requestAborted)
    {
        using var shutdown = _hub.Stopping.Register(
            static state => ((ChannelConnection)state!).BeginGracefulShutdown(1_500 + Random.Shared.Next(0, 7_000)),
            this);
        using var aborted = requestAborted.Register(
            static state =>
            {
                var conn = (ChannelConnection)state!;
                conn.Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "The connection closed."));
                conn.AbortTransport();
            },
            this);
        _hub.RegisterConnection(this);
        var hasKeepAlive = _stream is not null && _config.KeepAliveInterval > TimeSpan.Zero && _config.KeepAliveInterval != Timeout.InfiniteTimeSpan;
        if (hasKeepAlive && (_idleTimeoutTicks <= 0 || _config.KeepAliveInterval <= _config.IdleTimeout))
        {
            _keepAliveTimer = _time.CreateTimer(static state => ((ChannelConnection)state!).OnKeepAliveTick(), this, _config.KeepAliveInterval, Timeout.InfiniteTimeSpan);
        }
        else if (_idleTimeoutTicks > 0)
        {
            var idleTick = TimeSpan.FromSeconds(Math.Clamp(_config.IdleTimeout.TotalSeconds, 0.25, 30));
            _keepAliveTimer = _time.CreateTimer(static state => ((ChannelConnection)state!).OnIdleTick(), this, idleTick, Timeout.InfiniteTimeSpan);
        }

        var reader = ReadLoopAsync(requestAborted);
        var writer = WriteLoopAsync(requestAborted);
        var reauth = ReauthorizeLoopAsync(_cts.Token);
        try
        {
            await Task.WhenAny(reader, writer).ConfigureAwait(false);
            var closeWait = Volatile.Read(ref _close) is { } reason && ChannelCloseCodes.IsFastClose(reason.Code)
                ? _config.RevocationCloseTimeout
                : _config.CloseTimeout;
            if (!reader.IsCompleted && await Task.WhenAny(reader, Task.Delay(closeWait, _time, requestAborted)).ConfigureAwait(false) != reader)
            {
                AbortTransport();
            }

            await reader.ConfigureAwait(false);
        }
        finally
        {
            _keepAliveTimer?.Dispose();
            _keepAliveTimer = null;
            _hub.UnregisterConnection(this);
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed."));
            foreach (var channel in _channels.Keys) { _hub.Unsubscribe(this, channel); }
            _channels.Clear();
            _lastTopic = null;
            var writerWait = Volatile.Read(ref _close) is { } reason && ChannelCloseCodes.IsFastClose(reason.Code) && reason.Code != ChannelCloseCodes.ServerShuttingDown
                ? _config.RevocationCloseTimeout
                : _config.CloseTimeout;
            if (await Task.WhenAny(writer, Task.Delay(writerWait, _time, CancellationToken.None)).ConfigureAwait(false) != writer)
            {
                AbortTransport();
            }

            await writer.ConfigureAwait(false);
            _outbound.DrainAndRelease();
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
        if (CheckIdleExpired()) { return; }
        var hasTimeout = _config.KeepAliveTimeout > TimeSpan.Zero && _config.KeepAliveTimeout != Timeout.InfiniteTimeSpan;
        if (hasTimeout && Interlocked.CompareExchange(ref _awaitingPong, 1, 0) == 1)
        {
            _hub.RecordProjectError(Scope, ChannelCloseCodes.KeepAliveTimeout);
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.EndpointUnavailable, "keepalive_timeout", "Keep-alive timeout."));
            AbortTransport();
            return;
        }

        var ping = new OutboundFrame(ChannelWebSocketWire.PingFrame, 0, ChannelWebSocketWire.PingFrame.Length, -1);
        _outbound.TryEnqueue(in ping, deferSignal: false, out _, out _);
        _keepAliveTimer?.Change(hasTimeout ? _config.KeepAliveTimeout : _config.KeepAliveInterval, Timeout.InfiniteTimeSpan);
    }

    private long _lastPingSent;

    private void OnIdleTick()
    {
        if (Volatile.Read(ref _close) is not null || CheckIdleExpired()) { return; }
        if (_stream is not null && _config.KeepAliveInterval > TimeSpan.Zero && _config.KeepAliveInterval != Timeout.InfiniteTimeSpan)
        {
            var now = _time.GetTimestamp();
            var keepAliveTicks = (long)(_config.KeepAliveInterval.TotalSeconds * _time.TimestampFrequency);
            if (_lastPingSent == 0) { _lastPingSent = now; }
            if (now - _lastPingSent >= keepAliveTicks)
            {
                _lastPingSent = now;
                var ping = new OutboundFrame(ChannelWebSocketWire.PingFrame, 0, ChannelWebSocketWire.PingFrame.Length, -1);
                _outbound.TryEnqueue(in ping, deferSignal: false, out _, out _);
            }
        }

        var idleTick = TimeSpan.FromSeconds(Math.Clamp(_config.IdleTimeout.TotalSeconds, 0.25, 30));
        _keepAliveTimer?.Change(idleTick, Timeout.InfiniteTimeSpan);
    }

    private bool CheckIdleExpired()
    {
        if (_idleTimeoutTicks <= 0 || _channels.Count > 0) { return false; }
        if (_time.GetTimestamp() - Volatile.Read(ref _lastActivity) < _idleTimeoutTicks) { return false; }
        _hub.RecordProjectError(Scope, ChannelCloseCodes.IdleTimeout);
        Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, ChannelCloseCodes.IdleTimeout, "Closed after idle timeout."));
        return true;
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
        if (ChannelCloseCodes.IsImmediateAbort(reason.Code)) { return; }
        var closeBuf = new byte[127];
        var len = ChannelWebSocketWire.WriteCloseFrame(closeBuf, (ushort)reason.Status, reason.Code);
        var wait = ChannelCloseCodes.IsFastClose(reason.Code) ? _config.RevocationCloseTimeout : _config.CloseTimeout;
        using var timeout = new CancellationTokenSource(wait, _time);
        try { await stream.WriteAsync(closeBuf.AsMemory(0, len), timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { AbortTransport(); }
    }

    private async Task CloseSocketAsync(WebSocket socket)
    {
        var reason = Volatile.Read(ref _close) ?? new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed.");
        if (ChannelCloseCodes.IsImmediateAbort(reason.Code)) { socket.Abort(); return; }
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) { return; }
        var wait = ChannelCloseCodes.IsFastClose(reason.Code) ? _config.RevocationCloseTimeout : _config.CloseTimeout;
        using var timeout = new CancellationTokenSource(wait, _time);
        try { await socket.CloseOutputAsync(reason.Status, reason.Code, timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { socket.Abort(); }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_stream is not null) { await WriteStreamLoopAsync(_stream).ConfigureAwait(false); await CloseStreamAsync(_stream).ConfigureAwait(false); }
            else { await WriteSocketLoopAsync(_socket!, cancellationToken).ConfigureAwait(false); await CloseSocketAsync(_socket!).ConfigureAwait(false); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "The connection closed."));
        }
    }

    private async Task WriteStreamLoopAsync(Stream stream)
    {
        var batch = new OutboundFrame[WriteBatchSize];
        byte[]? coalesce = null;
        try
        {
            while (await _outbound.WaitToReadAsync().ConfigureAwait(false))
            {
                while (true)
                {
                    var count = _outbound.TryDequeueBatch(batch);
                    if (count == 0) { break; }
                    try
                    {
                        var first = batch[0];
                        if (count == 1 && first.HeaderLength != 0)
                        {
                            await stream.WriteAsync(first.WireMemory, CancellationToken.None).ConfigureAwait(false);
                            break;
                        }

                        var idx = 0;
                        var written = 0;
                        while (idx < count)
                        {
                            var item = batch[idx];
                            if (item.HeaderLength != 0)
                            {
                                var runBuf = item.Buffer;
                                var runOff = item.Offset;
                                var runLen = item.Length;
                                var next = idx + 1;
                                while (next < count)
                                {
                                    ref readonly var cand = ref batch[next];
                                    if (cand.HeaderLength == 0 || !ReferenceEquals(cand.Buffer, runBuf) || cand.Offset != runOff + runLen) { break; }
                                    runLen += cand.Length;
                                    next++;
                                }

                                if (written > 0 && runLen >= 4_096)
                                {
                                    await stream.WriteAsync(coalesce!.AsMemory(0, written), CancellationToken.None).ConfigureAwait(false);
                                    written = 0;
                                }

                                if (written == 0 && (next == count || runLen >= 4_096))
                                {
                                    await stream.WriteAsync(runBuf.AsMemory(runOff, runLen), CancellationToken.None).ConfigureAwait(false);
                                    idx = next;
                                    continue;
                                }
                            }

                            coalesce ??= ArrayPool<byte>.Shared.Rent(WriteCoalesceBytes);
                            var wireLen = item.HeaderLength != 0 ? item.Length : ChannelWebSocketWire.GetHeaderLength(item.Length) + item.Length;
                            if (written > 0 && written + wireLen > coalesce.Length)
                            {
                                await stream.WriteAsync(coalesce.AsMemory(0, written), CancellationToken.None).ConfigureAwait(false);
                                written = 0;
                            }

                            if (wireLen > coalesce.Length)
                            {
                                if (item.HeaderLength == 0)
                                {
                                    var h = ChannelWebSocketWire.WriteTextHeader(coalesce, item.Length);
                                    await stream.WriteAsync(coalesce.AsMemory(0, h), CancellationToken.None).ConfigureAwait(false);
                                }

                                await stream.WriteAsync(item.WireMemory, CancellationToken.None).ConfigureAwait(false);
                                idx++;
                                continue;
                            }

                            if (item.HeaderLength == 0) { written += ChannelWebSocketWire.WriteTextHeader(coalesce.AsSpan(written), item.Length); }
                            item.Buffer.AsSpan(item.Offset, item.Length).CopyTo(coalesce.AsSpan(written));
                            written += item.Length;
                            idx++;
                        }

                        if (written > 0) { await stream.WriteAsync(coalesce.AsMemory(0, written), CancellationToken.None).ConfigureAwait(false); }
                        if (count < batch.Length) { break; }
                    }
                    finally { batch.AsSpan(0, count).Clear(); }
                }
            }
        }
        finally { if (coalesce is not null) { ArrayPool<byte>.Shared.Return(coalesce); } }
    }

    private async Task WriteSocketLoopAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var batch = new OutboundFrame[WriteBatchSize];
        while (await _outbound.WaitToReadAsync().ConfigureAwait(false))
        {
            while (true)
            {
                var count = _outbound.TryDequeueBatch(batch);
                if (count == 0) { break; }
                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        var item = batch[i];
                        if (item.HeaderLength >= 0) { await socket.SendAsync(item.PayloadMemory, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false); }
                    }
                }
                finally { batch.AsSpan(0, count).Clear(); }
            }
        }
    }
}
