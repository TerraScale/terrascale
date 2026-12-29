using System.Buffers;
using System.Net.WebSockets;
using System.Text.Unicode;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

internal sealed partial class AppSocketConnection
{
    private async Task ReceiveLoopAsync(WebSocket socket)
    {
        var ct = _receiveCts.Token;
        while (!ct.IsCancellationRequested)
        {
            ValueWebSocketReceiveResult probe;
            try
            {
                probe = await socket.ReceiveAsync(Memory<byte>.Empty, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (WebSocketException ex)
            {
                HandleReceiveWebSocketError(ex);
                break;
            }
            catch (IOException)
            {
                RecordCloseCodeIfUnset(1006);
                Volatile.Write(ref _discardInbound, true);
                CancelAll();
                break;
            }

            if (probe.MessageType == WebSocketMessageType.Close)
            {
                HandlePeerClose(socket);
                break;
            }

            if (Volatile.Read(ref _closing))
            {
                if (!await DrainClosedMessageAsync(socket, probe.EndOfMessage, ct).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            var isBinary = probe.MessageType == WebSocketMessageType.Binary;
            byte[]? rented = null;
            var length = 0;
            try
            {
                if (!probe.EndOfMessage)
                {
                    var maxBytes = _options.MaxMessageBytes;
                    var size = Math.Min(InitialReceiveBufferBytes, maxBytes);
                    rented = ArrayPool<byte>.Shared.Rent(size);

                    while (true)
                    {
                        if (length == maxBytes)
                        {
                            var overflowBuf = new byte[1];
                            var extra = await socket.ReceiveAsync(overflowBuf.AsMemory(), ct).ConfigureAwait(false);
                            if (extra.MessageType == WebSocketMessageType.Close)
                            {
                                ReturnBuffer(ref rented);
                                HandlePeerClose(socket);
                                return;
                            }

                            if (extra.Count > 0 || !extra.EndOfMessage)
                            {
                                _metrics.MessageTooBigClosed();
                                ReturnBuffer(ref rented);
                                InitiateClose(WebSocketCloseStatus.MessageTooBig, "Message exceeds 64 KiB limit.", flushPending: false);
                                await WaitForPeerCloseAsync(socket, ct).ConfigureAwait(false);
                                return;
                            }

                            break;
                        }

                        if (length == rented.Length)
                        {
                            var nextSize = Math.Min(rented.Length * 2, maxBytes);
                            var grown = ArrayPool<byte>.Shared.Rent(nextSize);
                            Buffer.BlockCopy(rented, 0, grown, 0, length);
                            ArrayPool<byte>.Shared.Return(rented);
                            rented = grown;
                        }

                        var available = Math.Min(rented.Length - length, maxBytes - length);
                        var chunk = await socket.ReceiveAsync(rented.AsMemory(length, available), ct).ConfigureAwait(false);
                        if (chunk.MessageType == WebSocketMessageType.Close)
                        {
                            ReturnBuffer(ref rented);
                            HandlePeerClose(socket);
                            return;
                        }

                        length += chunk.Count;
                        if (chunk.EndOfMessage)
                        {
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ReturnBuffer(ref rented);
                break;
            }
            catch (WebSocketException ex)
            {
                ReturnBuffer(ref rented);
                HandleReceiveWebSocketError(ex);
                break;
            }
            catch (IOException)
            {
                ReturnBuffer(ref rented);
                RecordCloseCodeIfUnset(1006);
                Volatile.Write(ref _discardInbound, true);
                CancelAll();
                break;
            }

            if (!isBinary && length > 0 && !Utf8.IsValid(rented.AsSpan(0, length)))
            {
                _metrics.MalformedFrameClosed();
                ReturnBuffer(ref rented);
                InitiateClose(WebSocketCloseStatus.InvalidPayloadData, "Invalid UTF-8 text frame.", flushPending: false);
                continue;
            }

            if (!TryConsumeInboundRate())
            {
                _metrics.RateLimited();
                ReturnBuffer(ref rented);
                InitiateClose(WebSocketCloseStatus.PolicyViolation, "Message rate limit exceeded.", flushPending: false);
                continue;
            }

            _metrics.InboundMessage();
            if (!await EnqueueInboundAsync(rented, length, isBinary, ct).ConfigureAwait(false))
            {
                ReturnBuffer(ref rented);
                if (!Volatile.Read(ref _closing))
                {
                    break;
                }
            }
        }
    }

    private async Task<bool> DrainClosedMessageAsync(WebSocket socket, bool alreadyEnded, CancellationToken ct)
    {
        if (alreadyEnded)
        {
            return true;
        }

        var scratch = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            var drained = 0;
            while (drained <= _options.MaxMessageBytes)
            {
                var r = await socket.ReceiveAsync(scratch.AsMemory(), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    HandlePeerClose(socket);
                    return false;
                }

                drained += r.Count;
                if (r.EndOfMessage)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private async Task WaitForPeerCloseAsync(WebSocket socket, CancellationToken ct)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(1024);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await socket.ReceiveAsync(scratch.AsMemory(), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    HandlePeerClose(socket);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private void HandlePeerClose(WebSocket socket)
    {
        var status = socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
        var wireCode = AppSocketProtocol.NormalizeWireCloseCode((int)status);
        RecordCloseCodeIfUnset((int)status);
        _peerCloseReply = (WebSocketCloseStatus)wireCode;
    }

    private void HandleReceiveWebSocketError(WebSocketException ex)
    {
        var isProtocol = ex.WebSocketErrorCode is WebSocketError.HeaderError
            or WebSocketError.InvalidMessageType
            or WebSocketError.UnsupportedProtocol
            or WebSocketError.UnsupportedVersion
            or WebSocketError.Faulted;
        if (isProtocol)
        {
            _metrics.MalformedFrameClosed();
            InitiateClose(WebSocketCloseStatus.ProtocolError, "Malformed WebSocket frame.", flushPending: false);
        }
        else
        {
            RecordCloseCodeIfUnset(1006);
            Volatile.Write(ref _discardInbound, true);
            CancelAll();
        }
    }

    private async ValueTask<bool> EnqueueInboundAsync(byte[]? buffer, int length, bool binary, CancellationToken ct)
    {
        var shouldStart = false;
        while (true)
        {
            Task? waitTask = null;
            lock (_inboundGate)
            {
                if (Volatile.Read(ref _discardInbound) || Volatile.Read(ref _closing) || ct.IsCancellationRequested)
                {
                    return false;
                }

                _inboundQueue ??= new Queue<InboundItem>();
                var hasSpace = _inboundQueue.Count < _options.InboundQueueCapacity
                    && (_inboundQueue.Count == 0 || _inboundBytes + length <= _options.InboundQueueMaxBytes);
                if (hasSpace)
                {
                    _inboundQueue.Enqueue(new InboundItem(buffer, length, binary));
                    _inboundBytes += length;
                    if (!_inboundRunning)
                    {
                        _inboundRunning = true;
                        shouldStart = true;
                    }

                    break;
                }

                _inboundSpaceWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _inboundSpaceWaiter.Task;
            }

            try
            {
                await waitTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        if (shouldStart)
        {
            var task = Task.Run(ProcessInboundLoopAsync, CancellationToken.None);
            lock (_inboundGate)
            {
                _inboundTask = task;
            }
        }

        return true;
    }

    private async Task ProcessInboundLoopAsync()
    {
        while (true)
        {
            InboundItem item;
            TaskCompletionSource? waiter;
            lock (_inboundGate)
            {
                if (_inboundQueue is null || _inboundQueue.Count == 0 || Volatile.Read(ref _discardInbound))
                {
                    DrainUnusedInboundLocked();
                    _inboundRunning = false;
                    waiter = _inboundSpaceWaiter;
                    _inboundSpaceWaiter = null;
                    waiter?.TrySetResult();
                    return;
                }

                item = _inboundQueue.Dequeue();
                _inboundBytes -= item.Length;
                waiter = _inboundSpaceWaiter;
                _inboundSpaceWaiter = null;
            }

            waiter?.TrySetResult();

            try
            {
                await HandleInboundMessageAsync(item).ConfigureAwait(false);
            }
            finally
            {
                if (item.Buffer is not null)
                {
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }
            }
        }
    }

    private bool TryConsumeInboundRate()
    {
        var now = _time.GetTimestamp();
        var elapsed = now - _rateLastTimestamp;
        _rateLastTimestamp = now;
        if (elapsed > 0)
        {
            var burst = Math.Max(1, _options.MaxInboundMessageBurst);
            _rateTokens = Math.Min(burst, _rateTokens + (elapsed * _rateRefillPerTick));
        }

        if (_rateTokens < 1.0)
        {
            return false;
        }

        _rateTokens -= 1.0;
        return true;
    }

    private void DrainUnusedInboundLocked()
    {
        if (_inboundQueue is null)
        {
            return;
        }

        while (_inboundQueue.Count > 0)
        {
            var item = _inboundQueue.Dequeue();
            if (item.Buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(item.Buffer);
            }
        }

        _inboundBytes = 0;
    }
}
