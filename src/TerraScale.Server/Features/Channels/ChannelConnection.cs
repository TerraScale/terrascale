using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading.Channels;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelCloseReason(WebSocketCloseStatus Status, string Code, string Message);

public sealed partial class ChannelConnection : IDisposable
{
    private const int ChunkBytes = 4_096;
    private const int MaxChunkBytes = 65_536;
    private const int WriteCoalesceBytes = 65_536;
    private const int WriteBatchSize = 128;
    private const int FastFrameYieldBatch = 16;
    private const string SlowConsumer = ChannelCloseCodes.SlowConsumer;

    private readonly WebSocket? _socket;
    private readonly Stream? _stream;
    private readonly Action? _abort;
    private readonly ChannelHub _hub;
    private readonly ChannelsConfig _config;
    private readonly string? _callerKey;
    private readonly Func<CancellationToken, ValueTask<ChannelCloseReason?>> _reauthorize;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly OutboundQueue _outbound;
    private readonly Channel<bool> _reauthSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly Dictionary<string, ChannelTopic> _channels = new(StringComparer.Ordinal);
    private readonly List<ChannelConnection> _wakeList = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly int _batchLimit;
    private readonly double _tokensPerTick;
    private readonly long _idleTimeoutTicks;
    private readonly long _fragmentTimeoutTicks;
    private readonly long _errorThrottleTicks;
    private ChannelTopic? _lastTopic;
    private byte[]? _txSlab;
    private int _txSlabOffset;
    private ChannelCloseReason? _close;
    private ITimer? _keepAliveTimer;
    private int _awaitingPong;
    private double _tokens;
    private long _lastRefill;
    private long _lastActivity;
    private long _lastRateErrorTick;
    private int _consecutiveRateErrors;
    private int _consecutiveInvalidFrames;
    private int _inboundSinceQuotaCheck;

    public ChannelConnection(WebSocket socket, ChannelHub hub, ChannelScope scope, Func<CancellationToken, ValueTask<ChannelCloseReason?>> reauthorize, TimeProvider time, ILogger logger, string? callerKey = null)
        : this(socket, null, null, hub, scope, reauthorize, time, logger, callerKey)
    {
        ArgumentNullException.ThrowIfNull(socket);
    }

    internal ChannelConnection(Stream stream, Action abort, ChannelHub hub, ChannelScope scope, Func<CancellationToken, ValueTask<ChannelCloseReason?>> reauthorize, TimeProvider time, ILogger logger, string? callerKey = null)
        : this(null, stream, abort, hub, scope, reauthorize, time, logger, callerKey)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(abort);
    }

    private ChannelConnection(WebSocket? socket, Stream? stream, Action? abort, ChannelHub hub, ChannelScope scope, Func<CancellationToken, ValueTask<ChannelCloseReason?>> reauthorize, TimeProvider time, ILogger logger, string? callerKey)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(reauthorize);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _socket = socket;
        _stream = stream;
        _abort = abort;
        _hub = hub;
        _config = hub.Config;
        _callerKey = callerKey;
        _reauthorize = reauthorize;
        _time = time;
        _logger = logger;
        Scope = scope;
        Id = Ulid.NewUlid().ToString().ToLowerInvariant();
        IdUtf8 = Encoding.UTF8.GetBytes(Id);
        _outbound = new OutboundQueue(_config.SendQueueFrames, _config.MaxSendQueueBytes, hub);
        _batchLimit = Math.Clamp(_config.SendQueueFrames / 4, 1, 128);
        _tokensPerTick = (double)_config.InboundMessagesPerSecond / time.TimestampFrequency;
        _idleTimeoutTicks = _config.IdleTimeout == Timeout.InfiniteTimeSpan ? 0 : (long)(_config.IdleTimeout.TotalSeconds * time.TimestampFrequency);
        _fragmentTimeoutTicks = (long)(_config.FragmentTimeout.TotalSeconds * time.TimestampFrequency);
        _errorThrottleTicks = time.TimestampFrequency;
        _tokens = _config.InboundBurst;
        _lastRefill = time.GetTimestamp();
        _lastActivity = _lastRefill;
    }

    public string Id { get; }
    internal byte[] IdUtf8 { get; }
    public ChannelScope Scope { get; }

    public bool TryEnqueue(byte[] frame) => TryEnqueue(OutboundFrame.FromRawPayload(frame));

    internal bool TryEnqueue(in OutboundFrame frame) => TryEnqueue(in frame, out _);

    internal bool TryEnqueue(in OutboundFrame frame, out bool hitHighWater)
    {
        if (_outbound.TryEnqueue(in frame, deferSignal: false, out _, out hitHighWater)) { return true; }
        _hub.RecordProjectError(Scope, SlowConsumer);
        Terminate(new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, SlowConsumer, "The connection fell too far behind and was closed."));
        return false;
    }

    internal bool TryEnqueueDeferred(in OutboundFrame frame, List<ChannelConnection> wakeList, out bool hitHighWater)
    {
        if (_outbound.TryEnqueue(in frame, deferSignal: true, out var add, out hitHighWater))
        {
            if (add) { wakeList.Add(this); }
            return true;
        }

        _hub.RecordProjectError(Scope, SlowConsumer);
        Terminate(new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, SlowConsumer, "The connection fell too far behind and was closed."));
        return false;
    }

    internal void FlushSignal() => _outbound.FlushSignal();

    public void RequestReauthorize() => _reauthSignal.Writer.TryWrite(true);

    internal void BeginGracefulShutdown(int retryAfterMs)
    {
        if (Volatile.Read(ref _close) is not null) { return; }
        var err = OutboundFrame.CreatePreFramed(ChannelHub.ErrorFrame(
            string.Empty,
            ChannelCloseCodes.ServerShuttingDown,
            "The server is shutting down. Reconnect after retryAfterMs.",
            retryAfterMs));
        _outbound.TryEnqueue(in err, deferSignal: false, out _, out _);
        Terminate(new ChannelCloseReason(WebSocketCloseStatus.EndpointUnavailable, ChannelCloseCodes.ServerShuttingDown, "The server is shutting down."));
    }

    public void Terminate(ChannelCloseReason reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (Interlocked.CompareExchange(ref _close, reason, null) is not null) { return; }
        _outbound.Complete();
        if (ChannelCloseCodes.IsImmediateAbort(reason.Code))
        {
            if (reason.Code is SlowConsumer or ChannelCloseCodes.MemoryPressure)
            {
                _hub.RecordSlowConsumer();
            }

            _outbound.DrainAndRelease();
            AbortTransport();
        }
        else if (ChannelCloseCodes.IsFastClose(reason.Code))
        {
            _ = _cts.CancelAsync();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_stream is not null) { await ReadStreamMessagesAsync(_stream, cancellationToken).ConfigureAwait(false); }
            else { await ReadSocketMessagesAsync(_socket!, cancellationToken).ConfigureAwait(false); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogConnectionFailed(_logger, ex);
            Terminate(new ChannelCloseReason(WebSocketCloseStatus.InternalServerError, "internal_error", "The connection failed."));
        }
    }

    private async Task ReadStreamMessagesAsync(Stream stream, CancellationToken cancellationToken)
    {
        var rxBuf = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        byte[]? fragBuf = null;
        var buffered = 0;
        var fragLen = 0;
        long fragStart = 0;
        var inFrag = false;
        var fragAscii = true;
        try
        {
            while (Volatile.Read(ref _close) is null && !cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested)
            {
                if (buffered == rxBuf.Length && rxBuf.Length < MaxChunkBytes) { rxBuf = GrowReadBuffer(rxBuf, buffered); }
                var avail = rxBuf.Length - buffered;
                int read;
                if (inFrag && _fragmentTimeoutTicks > 0)
                {
                    using var fragCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    fragCts.CancelAfter(_config.FragmentTimeout);
                    try
                    {
                        read = await stream.ReadAsync(rxBuf.AsMemory(buffered, avail), fragCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                    {
                        _hub.RecordProjectError(Scope, ChannelCloseCodes.FragmentTimeout);
                        Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, ChannelCloseCodes.FragmentTimeout, "Incomplete WebSocket message timed out."));
                        return;
                    }
                }
                else
                {
                    read = await stream.ReadAsync(rxBuf.AsMemory(buffered, avail), _cts.Token).ConfigureAwait(false);
                }

                if (read == 0) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client.")); return; }
                buffered += read;
                RefillTokens();
                var pos = 0;
                var batchCount = 0;
                try
                {
                    while (pos < buffered && Volatile.Read(ref _close) is null)
                    {
                        if (!inFrag && ProcessFastFrames(rxBuf, buffered, ref pos, ref batchCount, out var yieldNow, out var fastRelayWrite))
                        {
                            if (!fastRelayWrite.IsCompletedSuccessfully) { await _hub.AwaitRelayWriteAsync(fastRelayWrite).ConfigureAwait(false); }
                            else if (yieldNow) { await Task.Yield(); }
                            continue;
                        }

                        if (pos >= buffered || Volatile.Read(ref _close) is not null) { break; }
                        if (!ChannelWebSocketWire.TryParseHeader(rxBuf.AsSpan(pos, buffered - pos), out var h)) { break; }
                        if (h.Rsv != 0 || !h.Masked || (h.PayloadLength & (1UL << 63)) != 0
                            || (h.HeaderLength == 8 && h.PayloadLength < 126)
                            || (h.HeaderLength == 14 && h.PayloadLength <= ushort.MaxValue))
                        {
                            Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, "protocol_error", "Invalid WebSocket frame."));
                            return;
                        }

                        if ((h.Opcode & 0x08) != 0)
                        {
                            if (!h.Fin || h.PayloadLength > 125)
                            {
                                Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, "protocol_error", "Invalid WebSocket control frame."));
                                return;
                            }

                            var ctrlBytes = h.HeaderLength + (int)h.PayloadLength;
                            if (buffered - pos < ctrlBytes) { break; }
                            var ctrlSpan = rxBuf.AsSpan(pos + h.HeaderLength, (int)h.PayloadLength);
                            ChannelWebSocketWire.UnmaskInPlace(ctrlSpan, h.MaskKey);
                            pos += ctrlBytes;
                            if (h.Opcode == 0x8)
                            {
                                Terminate(ReadClose(ctrlSpan));
                                return;
                            }

                            if (h.Opcode == 0x9)
                            {
                                var pong = GC.AllocateUninitializedArray<byte>(2 + ctrlSpan.Length);
                                pong[0] = 0x8A;
                                pong[1] = (byte)ctrlSpan.Length;
                                ctrlSpan.CopyTo(pong.AsSpan(2));
                                var pongFrame = new OutboundFrame(pong, 0, pong.Length, -1);
                                _outbound.TryEnqueue(in pongFrame, deferSignal: false, out _, out _);
                            }
                            else if (h.Opcode == 0xA) { OnPongReceived(); }
                            else { Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, "protocol_error", "Unsupported WebSocket control opcode.")); return; }
                            continue;
                        }

                        if (!inFrag)
                        {
                            if (h.Opcode == 0x2) { Accept(WebSocketMessageType.Binary); return; }
                            if (h.Opcode != 0x1) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, "protocol_error", "Unsupported WebSocket opcode.")); return; }
                        }
                        else if (h.Opcode != 0x0) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, "protocol_error", "Expected WebSocket continuation frame.")); return; }

                        var max = _config.MaxFrameBytes;
                        if ((ulong)fragLen + h.PayloadLength > (ulong)max)
                        {
                            Terminate(new ChannelCloseReason(WebSocketCloseStatus.MessageTooBig, "frame_too_large", $"Messages are limited to {max} bytes."));
                            return;
                        }

                        var plen = (int)h.PayloadLength;
                        var frameBytes = h.HeaderLength + plen;
                        if (h.Fin && !inFrag && frameBytes <= rxBuf.Length) { break; }

                        if (inFrag && _fragmentTimeoutTicks > 0 && _time.GetTimestamp() - fragStart > _fragmentTimeoutTicks)
                        {
                            _hub.RecordProjectError(Scope, ChannelCloseCodes.FragmentTimeout);
                            Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, ChannelCloseCodes.FragmentTimeout, "Incomplete WebSocket message timed out."));
                            return;
                        }

                        FlushWakes();
                        batchCount = 0;
                        if (!inFrag) { fragAscii = true; fragStart = _time.GetTimestamp(); }
                        pos += h.HeaderLength;
                        fragBuf ??= ArrayPool<byte>.Shared.Rent(max);
                        var copied = Math.Min(plen, buffered - pos);
                        if (copied > 0)
                        {
                            rxBuf.AsSpan(pos, copied).CopyTo(fragBuf.AsSpan(fragLen));
                            if (!ChannelWebSocketWire.UnmaskInPlace(fragBuf.AsSpan(fragLen, copied), h.MaskKey, 0)) { fragAscii = false; }
                            pos += copied;
                        }

                        var maskOff = copied;
                        while (maskOff < plen)
                        {
                            int got;
                            if (_fragmentTimeoutTicks > 0)
                            {
                                using var fragCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                                fragCts.CancelAfter(_config.FragmentTimeout);
                                try
                                {
                                    got = await stream.ReadAsync(fragBuf.AsMemory(fragLen + maskOff, plen - maskOff), fragCts.Token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                                {
                                    _hub.RecordProjectError(Scope, ChannelCloseCodes.FragmentTimeout);
                                    Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, ChannelCloseCodes.FragmentTimeout, "Incomplete WebSocket message timed out."));
                                    return;
                                }
                            }
                            else
                            {
                                got = await stream.ReadAsync(fragBuf.AsMemory(fragLen + maskOff, plen - maskOff), _cts.Token).ConfigureAwait(false);
                            }

                            if (got == 0) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client.")); return; }
                            if (!ChannelWebSocketWire.UnmaskInPlace(fragBuf.AsSpan(fragLen + maskOff, got), h.MaskKey, maskOff)) { fragAscii = false; }
                            maskOff += got;
                        }

                        fragLen += plen;
                        if (h.Fin)
                        {
                            inFrag = false;
                            var totalLen = fragLen;
                            var validAscii = fragAscii;
                            fragLen = 0;
                            fragAscii = true;
                            RefillTokens();
                            Handle(fragBuf, 0, totalLen, knownValidUtf8: validAscii, out var relayWrite);
                            if (!relayWrite.IsCompletedSuccessfully) { await _hub.AwaitRelayWriteAsync(relayWrite).ConfigureAwait(false); }
                            ArrayPool<byte>.Shared.Return(fragBuf);
                            fragBuf = null;
                        }
                        else { inFrag = true; }
                    }
                }
                finally { FlushWakes(); }

                var rem = buffered - pos;
                if (rem > 0 && pos > 0) { Buffer.BlockCopy(rxBuf, pos, rxBuf, 0, rem); }
                buffered = rem;
                if (read >= (rxBuf.Length >> 1) && rxBuf.Length < MaxChunkBytes) { rxBuf = GrowReadBuffer(rxBuf, buffered); }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rxBuf);
            if (fragBuf is not null) { ArrayPool<byte>.Shared.Return(fragBuf); }
        }
    }

    private bool ProcessFastFrames(byte[] rxBuf, int buffered, ref int pos, ref int batchCount, out bool yieldNow, out ValueTask relayWrite)
    {
        yieldNow = false;
        relayWrite = ValueTask.CompletedTask;
        while (pos < buffered && Volatile.Read(ref _close) is null)
        {
            if (!TryReadTextHeader(rxBuf.AsSpan(pos, buffered - pos), out var h)) { return false; }
            var length = (int)h.PayloadLength;
            var payloadOffset = pos + h.HeaderLength;
            var isAscii = ChannelWebSocketWire.UnmaskInPlace(rxBuf.AsSpan(payloadOffset, length), h.MaskKey);
            pos = payloadOffset + length;
            var shouldYield = HandleStream(rxBuf, payloadOffset, length, isAscii, buffered, ref pos, out var pendingRelay);
            if (!pendingRelay.IsCompletedSuccessfully)
            {
                if (_wakeList.Count > 0) { FlushWakes(); }
                batchCount = 0;
                relayWrite = pendingRelay;
                return true;
            }

            if (pos == buffered || shouldYield || ++batchCount >= FastFrameYieldBatch)
            {
                if (_wakeList.Count > 0) { FlushWakes(); }
                batchCount = 0;
                if (shouldYield || pos < buffered)
                {
                    yieldNow = true;
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryReadTextHeader(ReadOnlySpan<byte> source, out WsFrameHeader header) =>
        ChannelWebSocketWire.TryParseHeader(source, out header)
        && header.Fin && header.Rsv == 0 && header.Masked && header.Opcode == 0x1
        && header.PayloadLength <= (ulong)_config.MaxFrameBytes
        && (header.HeaderLength != 8 || header.PayloadLength >= 126)
        && (header.HeaderLength != 14 || header.PayloadLength > ushort.MaxValue)
        && (int)header.PayloadLength <= source.Length - header.HeaderLength;

    private static byte[] GrowReadBuffer(byte[] current, int buffered)
    {
        var nextSize = Math.Min(MaxChunkBytes, current.Length * 4);
        var larger = ArrayPool<byte>.Shared.Rent(nextSize);
        if (buffered > 0) { Buffer.BlockCopy(current, 0, larger, 0, buffered); }
        ArrayPool<byte>.Shared.Return(current);
        return larger;
    }

    private async Task ReadSocketMessagesAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            while (socket.State is WebSocketState.Open or WebSocketState.CloseSent && !cancellationToken.IsCancellationRequested)
            {
                var first = await socket.ReceiveAsync(chunk.AsMemory(0, ChunkBytes), cancellationToken).ConfigureAwait(false);
                if (first.MessageType == WebSocketMessageType.Close) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client.")); return; }
                if (first.EndOfMessage)
                {
                    if (!Accept(first.MessageType)) { return; }
                    RefillTokens();
                    Handle(chunk, 0, first.Count, knownValidUtf8: true, out var relayWrite);
                    if (!relayWrite.IsCompletedSuccessfully) { await _hub.AwaitRelayWriteAsync(relayWrite).ConfigureAwait(false); }
                    continue;
                }

                if (!await ReadLargeSocketAsync(socket, chunk, first, cancellationToken).ConfigureAwait(false)) { return; }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(chunk); }
    }

    private async Task<bool> ReadLargeSocketAsync(WebSocket socket, byte[] chunk, ValueWebSocketReceiveResult first, CancellationToken cancellationToken)
    {
        var max = _config.MaxFrameBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(max);
        try
        {
            chunk.AsSpan(0, first.Count).CopyTo(buffer);
            var length = first.Count;
            var result = first;
            while (!result.EndOfMessage)
            {
                if (length >= max) { _hub.RecordProjectError(Scope, ChannelCloseCodes.FrameTooLarge); Terminate(new ChannelCloseReason(WebSocketCloseStatus.MessageTooBig, "frame_too_large", $"Messages are limited to {max} bytes.")); return false; }
                using var fragCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
                fragCts.CancelAfter(_config.FragmentTimeout);
                try
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length, max - length), fragCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested)
                {
                    _hub.RecordProjectError(Scope, ChannelCloseCodes.FragmentTimeout);
                    Terminate(new ChannelCloseReason(WebSocketCloseStatus.ProtocolError, ChannelCloseCodes.FragmentTimeout, "Incomplete WebSocket message timed out."));
                    return false;
                }

                if (result.MessageType == WebSocketMessageType.Close) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client.")); return false; }
                length += result.Count;
            }

            if (!Accept(first.MessageType)) { return false; }
            RefillTokens();
            Handle(buffer, 0, length, knownValidUtf8: true, out var relayWrite);
            if (!relayWrite.IsCompletedSuccessfully) { await _hub.AwaitRelayWriteAsync(relayWrite).ConfigureAwait(false); }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private bool Accept(WebSocketMessageType type)
    {
        if (type == WebSocketMessageType.Text) { return true; }
        Terminate(new ChannelCloseReason(WebSocketCloseStatus.InvalidMessageType, "invalid_message", "Only JSON text messages are accepted."));
        return false;
    }

    private void RefillTokens()
    {
        var now = _time.GetTimestamp();
        var delta = now - _lastRefill;
        if (delta > 0)
        {
            _lastRefill = now;
            _tokens = Math.Min(_config.InboundBurst, _tokens + (delta * _tokensPerTick));
        }
    }

    private bool TakeToken()
    {
        if (_tokens >= 1) { _tokens -= 1; return true; }
        RefillTokens();
        if (_tokens < 1) { return false; }
        _tokens -= 1;
        return true;
    }

    private static ChannelCloseReason ReadClose(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0) { return new(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client."); }
        if (payload.Length < 2 || BinaryPrimitives.ReadUInt16BigEndian(payload) is
            < 1000 or 1004 or 1005 or 1006 or (> 1014 and < 3000) or >= 5000)
        {
            return new(WebSocketCloseStatus.ProtocolError, "protocol_error", "Invalid WebSocket close status.");
        }
        if (!Utf8.IsValid(payload[2..])) { return InvalidText; }
        return new((WebSocketCloseStatus)BinaryPrimitives.ReadUInt16BigEndian(payload), "closed", "Closed by client.");
    }

    private static readonly ChannelCloseReason InvalidText =
        new(WebSocketCloseStatus.InvalidPayloadData, "invalid_utf8", "Text frames must contain valid UTF-8.");

    private void Handle(byte[] buffer, int payloadOffset, int payloadLength, bool knownValidUtf8, out ValueTask relayWrite)
    {
        var cursor = 0;
        HandleStream(buffer, payloadOffset, payloadLength, knownValidUtf8, 0, ref cursor, out relayWrite);
    }

    private bool HandleStream(byte[] buffer, int payloadOffset, int payloadLength, bool knownValidUtf8, int end, ref int cursor, out ValueTask relayWrite)
    {
        var deferWakes = cursor < end;
        relayWrite = ValueTask.CompletedTask;
        var payload = buffer.AsSpan(payloadOffset, payloadLength);
        if (!knownValidUtf8 && !Utf8.IsValid(payload)) { _hub.RecordProjectError(Scope, ChannelCloseCodes.InvalidUtf8); Terminate(InvalidText); return false; }
        var ok = ChannelFrameCodec.TryParse(payload, relay: false, out var parsed);
        if (Volatile.Read(ref _close) is not null) { return false; }
        if (!ok)
        {
            _hub.RecordProjectError(Scope, ChannelCloseCodes.InvalidMessage);
            Error(string.Empty, "invalid_message", "Messages must be JSON objects with op and channel.");
            if (++_consecutiveInvalidFrames >= _config.MaxConsecutiveInvalidFrames)
            {
                Terminate(new ChannelCloseReason(WebSocketCloseStatus.InvalidMessageType, ChannelCloseCodes.InvalidMessage, "Too many invalid messages."));
            }

            return false;
        }

        _consecutiveInvalidFrames = 0;
        if (!TakeToken() || !_hub.TryTakeCallerInbound(_callerKey) || !_hub.TryTakeProjectInbound(Scope.ProjectId))
        {
            _hub.RecordProjectError(Scope, ChannelCloseCodes.RateLimited);
            var now = _time.GetTimestamp();
            if (now - _lastRateErrorTick >= _errorThrottleTicks)
            {
                _lastRateErrorTick = now;
                Error(GetChannelString(in parsed), "rate_limited", $"Send at most {_config.InboundMessagesPerSecond} messages per second.");
            }

            if (++_consecutiveRateErrors >= _config.MaxConsecutiveRateLimitErrors)
            {
                Terminate(new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, ChannelCloseCodes.RateLimited, "Rate limit exceeded repeatedly."));
            }

            return true;
        }

        _consecutiveRateErrors = 0;
        Volatile.Write(ref _lastActivity, _time.GetTimestamp());
        if (++_inboundSinceQuotaCheck >= 100)
        {
            _inboundSinceQuotaCheck = 0;
            RequestReauthorize();
        }

        var op = ChannelFrameCodec.ParseOp(in parsed);
        if (op == ChannelClientOp.Broadcast && TryGetSubscribed(in parsed, out var topic))
        {
            if (!parsed.HasEvent || !(parsed.EventSafeAscii ? parsed.EventUtf8.Length is > 0 and <= ChannelNames.MaxEventLength : ChannelNames.IsValidEvent(parsed.EventString)))
            {
                Error(topic.Name, "invalid_event", $"event must be 1 to {ChannelNames.MaxEventLength} characters.");
                return false;
            }

            if (deferWakes && _tokens >= 1 && parsed.EventSafeAscii && _hub.CanPublishDirect
                && TryGroupBroadcasts(topic, buffer, payloadOffset, in parsed, end, ref cursor, out relayWrite, out var yieldNow))
            {
                return yieldNow;
            }

            _hub.RecordProjectInboundOp(Scope, payloadLength);
            var highWater = BroadcastLocal(topic, in parsed, deferWakes);
            relayWrite = _hub.PublishBroadcast(topic.Subject, buffer, payloadOffset, in parsed);
            return highWater;
        }

        var channel = GetChannelString(in parsed);
        if (!ChannelNames.IsValid(channel))
        {
            _hub.RecordProjectError(Scope, "invalid_channel");
            Error(string.Empty, "invalid_channel", "Channel names are 1 to 96 letters, digits, underscores, colons or hyphens.");
            return false;
        }

        switch (op)
        {
            case ChannelClientOp.Subscribe:
                _hub.RecordProjectTraffic(Scope, 1, 0, payloadLength, 0);
                Subscribe(channel);
                break;
            case ChannelClientOp.Unsubscribe:
                _hub.RecordProjectTraffic(Scope, 1, 0, payloadLength, 0);
                if (_channels.Remove(channel))
                {
                    if (_lastTopic is not null && string.Equals(_lastTopic.Name, channel, StringComparison.Ordinal)) { _lastTopic = null; }
                    _hub.Unsubscribe(this, channel);
                }

                TryEnqueue(OutboundFrame.CreatePreFramed(ChannelHub.Serialize(new ChannelServerFrame(ChannelOps.Unsubscribed, channel))));
                break;
            case ChannelClientOp.Broadcast:
                Error(channel, "not_subscribed", $"Subscribe to '{channel}' before broadcasting.");
                break;
            case ChannelClientOp.Track:
                _hub.RecordProjectInboundOp(Scope, payloadLength);
                Track(channel, parsed.DataUtf8, parsed.HasData);
                break;
            case ChannelClientOp.Untrack:
                _hub.RecordProjectTraffic(Scope, 1, 0, payloadLength, 0);
                if (_channels.ContainsKey(channel)) { _hub.Untrack(this, channel); }
                break;
            default:
                _hub.RecordProjectError(Scope, "invalid_op");
                Error(channel, "invalid_op", "op must be subscribe, unsubscribe, broadcast, track or untrack.");
                break;
        }

        return false;
    }

    private bool TryGetSubscribed(in ParsedFrame parsed, out ChannelTopic topic)
    {
        topic = null!;
        if (!parsed.HasSlot2) { return false; }
        if (parsed.Slot2String is null)
        {
            var utf8 = parsed.Slot2Utf8;
            if (_lastTopic is { } last && utf8.SequenceEqual(last.NameUtf8)) { topic = last; return true; }
            if (utf8.Length is > 0 and <= ChannelNames.MaxLength)
            {
                Span<char> chars = stackalloc char[ChannelNames.MaxLength];
                if (Ascii.ToUtf16(utf8, chars, out var written) == OperationStatus.Done
                    && _channels.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(chars[..written], out var found))
                {
                    _lastTopic = topic = found;
                    return true;
                }
            }

            return false;
        }

        if (_channels.TryGetValue(parsed.Slot2String, out var existing)) { _lastTopic = topic = existing; return true; }
        return false;
    }

    private static string GetChannelString(in ParsedFrame parsed) =>
        !parsed.HasSlot2 ? string.Empty : parsed.Slot2String ?? Encoding.UTF8.GetString(parsed.Slot2Utf8);

    private void Subscribe(string channel)
    {
        if (!_channels.ContainsKey(channel) && _channels.Count >= _config.MaxSubscriptionsPerConnection)
        {
            Error(channel, "subscription_limit", $"A connection may subscribe to at most {_config.MaxSubscriptionsPerConnection} channels.");
            return;
        }

        if (_hub.Subscribe(this, channel, out var topic) is { } refused) { Error(channel, refused.Code, refused.Message); return; }
        if (topic is not null) { _channels[channel] = _lastTopic = topic; }
    }

    private void Track(string channel, ReadOnlySpan<byte> rawData, bool hasData)
    {
        if (!_channels.ContainsKey(channel)) { Error(channel, "not_subscribed", $"Subscribe to '{channel}' before tracking presence."); return; }
        if (hasData && rawData.Length > _config.MaxPresenceDataBytes) { _hub.RecordProjectError(Scope, "presence_too_large"); Error(channel, "presence_too_large", $"Presence data is limited to {_config.MaxPresenceDataBytes} bytes."); return; }
        JsonElement value;
        try
        {
            value = hasData
                ? JsonElement.Parse(rawData, new JsonDocumentOptions { MaxDepth = _config.MaxJsonDepth })
                : ChannelHub.NullElement;
        }
        catch (JsonException)
        {
            _hub.RecordProjectError(Scope, ChannelCloseCodes.InvalidMessage);
            Error(channel, ChannelCloseCodes.InvalidMessage, "Presence data must be valid JSON.");
            return;
        }

        if (_hub.Track(this, channel, value) is { } refused) { Error(channel, refused.Code, refused.Message); }
    }

    private void Error(string channel, string code, string message) =>
        TryEnqueue(OutboundFrame.CreatePreFramed(ChannelHub.ErrorFrame(channel, code, message)));

    private void FlushWakes()
    {
        for (var i = 0; i < _wakeList.Count; i++) { _wakeList[i].FlushSignal(); }
        _wakeList.Clear();
    }

    [LoggerMessage(EventId = 9303, Level = LogLevel.Warning, Message = "Channel connection failed")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);
}
