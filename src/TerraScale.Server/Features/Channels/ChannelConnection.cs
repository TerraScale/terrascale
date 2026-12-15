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
    private const int FastChunkBytes = 8_192;
    private const int WriteCoalesceBytes = 65_536;
    private const int WriteBatchSize = 128;
    private const string SlowConsumer = "slow_consumer";

    private readonly WebSocket? _socket;
    private readonly Stream? _stream;
    private readonly Action? _abort;
    private readonly ChannelHub _hub;
    private readonly ChannelsConfig _config;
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
    private ChannelTopic? _lastTopic;
    private byte[]? _txSlab;
    private int _txSlabOffset;
    private ChannelCloseReason? _close;
    private ITimer? _keepAliveTimer;
    private int _awaitingPong;
    private double _tokens;
    private long _lastRefill;

    public ChannelConnection(WebSocket socket, ChannelHub hub, ChannelScope scope, Func<CancellationToken, ValueTask<ChannelCloseReason?>> reauthorize, TimeProvider time, ILogger logger)
        : this(socket, null, null, hub, scope, reauthorize, time, logger)
    {
        ArgumentNullException.ThrowIfNull(socket);
    }

    internal ChannelConnection(Stream stream, Action abort, ChannelHub hub, ChannelScope scope, Func<CancellationToken, ValueTask<ChannelCloseReason?>> reauthorize, TimeProvider time, ILogger logger)
        : this(null, stream, abort, hub, scope, reauthorize, time, logger)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(abort);
    }

    private ChannelConnection(WebSocket? socket, Stream? stream, Action? abort, ChannelHub hub, ChannelScope scope, Func<CancellationToken, ValueTask<ChannelCloseReason?>> reauthorize, TimeProvider time, ILogger logger)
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
        _reauthorize = reauthorize;
        _time = time;
        _logger = logger;
        Scope = scope;
        Id = Ulid.NewUlid().ToString().ToLowerInvariant();
        IdUtf8 = Encoding.UTF8.GetBytes(Id);
        _outbound = new OutboundQueue(_config.SendQueueFrames);
        _batchLimit = Math.Clamp(_config.SendQueueFrames / 4, 1, 64);
        _tokensPerTick = (double)_config.InboundMessagesPerSecond / time.TimestampFrequency;
        _tokens = _config.InboundBurst;
        _lastRefill = time.GetTimestamp();
    }

    public string Id { get; }
    internal byte[] IdUtf8 { get; }
    public ChannelScope Scope { get; }

    public bool TryEnqueue(byte[] frame) => TryEnqueue(OutboundFrame.FromRawPayload(frame));

    internal bool TryEnqueue(in OutboundFrame frame) => TryEnqueue(in frame, out _);

    internal bool TryEnqueue(in OutboundFrame frame, out bool hitHighWater)
    {
        if (_outbound.TryEnqueue(in frame, deferSignal: false, out _, out hitHighWater)) { return true; }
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

        Terminate(new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, SlowConsumer, "The connection fell too far behind and was closed."));
        return false;
    }

    internal void FlushSignal() => _outbound.FlushSignal();

    public void RequestReauthorize() => _reauthSignal.Writer.TryWrite(true);

    public void Terminate(ChannelCloseReason reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (Interlocked.CompareExchange(ref _close, reason, null) is not null) { return; }
        _outbound.Complete();
        if (reason.Code == SlowConsumer) { AbortTransport(); }
    }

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
        var inFrag = false;
        try
        {
            while (Volatile.Read(ref _close) is null && !cancellationToken.IsCancellationRequested)
            {
                if (buffered == rxBuf.Length && rxBuf.Length < FastChunkBytes) { rxBuf = GrowReadBuffer(rxBuf, buffered); }
                var avail = rxBuf.Length - buffered;
                var read = await stream.ReadAsync(rxBuf.AsMemory(buffered, avail), CancellationToken.None).ConfigureAwait(false);
                if (read == 0) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client.")); return; }
                buffered += read;
                RefillTokens();
                var pos = 0;
                var batchCount = 0;
                try
                {
                    while (pos < buffered && Volatile.Read(ref _close) is null)
                    {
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
                        if (h.Fin && !inFrag)
                        {
                            if (buffered - pos >= frameBytes)
                            {
                                var payload = rxBuf.AsSpan(pos + h.HeaderLength, plen);
                                ChannelWebSocketWire.UnmaskInPlace(payload, h.MaskKey);
                                pos += frameBytes;
                                var hasMore = pos < buffered;
                                var yieldNow = Handle(payload, deferWakes: hasMore);
                                if (!hasMore || yieldNow)
                                {
                                    if (_wakeList.Count > 0) { FlushWakes(); }
                                    batchCount = 0;
                                    if (yieldNow) { await Task.Yield(); }
                                }
                                else if (++batchCount >= _batchLimit) { FlushWakes(); batchCount = 0; }
                                continue;
                            }

                            if (frameBytes <= rxBuf.Length) { break; }
                        }

                        FlushWakes();
                        batchCount = 0;
                        pos += h.HeaderLength;
                        fragBuf ??= ArrayPool<byte>.Shared.Rent(max);
                        var copied = Math.Min(plen, buffered - pos);
                        if (copied > 0)
                        {
                            rxBuf.AsSpan(pos, copied).CopyTo(fragBuf.AsSpan(fragLen));
                            ChannelWebSocketWire.UnmaskInPlace(fragBuf.AsSpan(fragLen, copied), h.MaskKey, 0);
                            pos += copied;
                        }

                        var maskOff = copied;
                        while (maskOff < plen)
                        {
                            var got = await stream.ReadAsync(fragBuf.AsMemory(fragLen + maskOff, plen - maskOff), CancellationToken.None).ConfigureAwait(false);
                            if (got == 0) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client.")); return; }
                            ChannelWebSocketWire.UnmaskInPlace(fragBuf.AsSpan(fragLen + maskOff, got), h.MaskKey, maskOff);
                            maskOff += got;
                        }

                        fragLen += plen;
                        if (h.Fin)
                        {
                            inFrag = false;
                            var totalLen = fragLen;
                            fragLen = 0;
                            RefillTokens();
                            Handle(fragBuf.AsSpan(0, totalLen), deferWakes: false);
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
                if (read >= 2_048 && rxBuf.Length < FastChunkBytes) { rxBuf = GrowReadBuffer(rxBuf, buffered); }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rxBuf);
            if (fragBuf is not null) { ArrayPool<byte>.Shared.Return(fragBuf); }
        }
    }

    private static byte[] GrowReadBuffer(byte[] current, int buffered)
    {
        var larger = ArrayPool<byte>.Shared.Rent(FastChunkBytes);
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
                    Handle(chunk.AsSpan(0, first.Count), deferWakes: false);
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
                if (length >= max) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.MessageTooBig, "frame_too_large", $"Messages are limited to {max} bytes.")); return false; }
                result = await socket.ReceiveAsync(buffer.AsMemory(length, max - length), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) { Terminate(new ChannelCloseReason(WebSocketCloseStatus.NormalClosure, "closed", "Closed by client.")); return false; }
                length += result.Count;
            }

            if (!Accept(first.MessageType)) { return false; }
            RefillTokens();
            Handle(buffer.AsSpan(0, length), deferWakes: false);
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

    private bool Handle(ReadOnlySpan<byte> payload, bool deferWakes)
    {
        if (_stream is not null && !Utf8.IsValid(payload)) { Terminate(InvalidText); return false; }
        var ok = ChannelFrameCodec.TryParse(payload, relay: false, out var parsed);
        if (Volatile.Read(ref _close) is not null) { return false; }
        if (!ok) { Error(string.Empty, "invalid_message", "Messages must be JSON objects with op and channel."); return false; }
        if (!TakeToken()) { Error(GetChannelString(in parsed), "rate_limited", $"Send at most {_config.InboundMessagesPerSecond} messages per second."); return false; }
        var op = ChannelFrameCodec.ParseOp(in parsed);
        if (op == ChannelClientOp.Broadcast && TryGetSubscribed(in parsed, out var topic))
        {
            if (!parsed.HasEvent || !(parsed.EventSafeAscii ? parsed.EventUtf8.Length is > 0 and <= ChannelNames.MaxEventLength : ChannelNames.IsValidEvent(parsed.EventString)))
            {
                Error(topic.Name, "invalid_event", $"event must be 1 to {ChannelNames.MaxEventLength} characters.");
                return false;
            }

            return _hub.BroadcastFast(topic, this, ref _txSlab, ref _txSlabOffset, deferWakes ? _wakeList : null, parsed.EventUtf8, parsed.EventSafeAscii, parsed.EventString, parsed.DataUtf8, parsed.HasData);
        }

        var channel = GetChannelString(in parsed);
        if (!ChannelNames.IsValid(channel)) { Error(channel, "invalid_channel", "Channel names are 1 to 96 letters, digits, underscores, colons or hyphens."); return false; }
        switch (op)
        {
            case ChannelClientOp.Subscribe:
                Subscribe(channel);
                break;
            case ChannelClientOp.Unsubscribe:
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
                Track(channel, parsed.DataUtf8, parsed.HasData);
                break;
            case ChannelClientOp.Untrack:
                if (_channels.ContainsKey(channel)) { _hub.Untrack(this, channel); }
                break;
            default:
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
        if (hasData && rawData.Length > _config.MaxPresenceDataBytes) { Error(channel, "presence_too_large", $"Presence data is limited to {_config.MaxPresenceDataBytes} bytes."); return; }
        var value = hasData ? JsonElement.Parse(rawData) : ChannelHub.NullElement;
        if (_hub.Track(this, channel, value) is { } refused) { Error(channel, refused.Code, refused.Message); }
    }

    private void Error(string channel, string code, string message) =>
        TryEnqueue(OutboundFrame.CreatePreFramed(ChannelHub.ErrorFrame(channel, code, message)));

    private void FlushWakes()
    {
        for (var i = 0; i < _wakeList.Count; i++) { _wakeList[i].FlushSignal(); }
        _wakeList.Clear();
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

                        var contiguous = first.HeaderLength != 0;
                        var total = first.Length;
                        if (contiguous)
                        {
                            for (var i = 1; i < count; i++)
                            {
                                ref readonly var next = ref batch[i];
                                if (next.HeaderLength == 0 || !ReferenceEquals(next.Buffer, first.Buffer) || next.Offset != first.Offset + total) { contiguous = false; break; }
                                total += next.Length;
                            }
                        }

                        if (contiguous)
                        {
                            await stream.WriteAsync(first.Buffer.AsMemory(first.Offset, total), CancellationToken.None).ConfigureAwait(false);
                            if (count < batch.Length) { break; }
                            continue;
                        }

                        coalesce ??= ArrayPool<byte>.Shared.Rent(WriteCoalesceBytes);
                        var written = 0;
                        for (var i = 0; i < count; i++)
                        {
                            var item = batch[i];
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
                                continue;
                            }

                            if (item.HeaderLength == 0) { written += ChannelWebSocketWire.WriteTextHeader(coalesce.AsSpan(written), item.Length); }
                            item.Buffer.AsSpan(item.Offset, item.Length).CopyTo(coalesce.AsSpan(written));
                            written += item.Length;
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

    [LoggerMessage(EventId = 7703, Level = LogLevel.Warning, Message = "Channel connection failed")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);
}
