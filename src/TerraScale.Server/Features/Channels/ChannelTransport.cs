using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Primitives;
using NATS.Client.Core;

namespace TerraScale.Server.Features.Channels;

internal enum ChannelClientOp : byte { None, Subscribe, Unsubscribe, Broadcast, Track, Untrack }

internal readonly record struct OutboundFrame(byte[] Buffer, int Offset, int Length, int HeaderLength)
{
    public ReadOnlyMemory<byte> WireMemory => Buffer.AsMemory(Offset, Length);
    public ReadOnlyMemory<byte> PayloadMemory => Buffer.AsMemory(Offset + HeaderLength, Length - HeaderLength);
    public static OutboundFrame FromRawPayload(byte[] payload) => new(payload, 0, payload.Length, 0);

    public static OutboundFrame CreatePreFramed(ReadOnlySpan<byte> payload)
    {
        var h = ChannelWebSocketWire.GetHeaderLength(payload.Length);
        var buf = GC.AllocateUninitializedArray<byte>(h + payload.Length);
        ChannelWebSocketWire.WriteTextHeader(buf, payload.Length);
        payload.CopyTo(buf.AsSpan(h));
        return new OutboundFrame(buf, 0, buf.Length, h);
    }
}

internal sealed class OutboundQueue : IValueTaskSource<bool>
{
    private const int InitialQueueFrames = 16;

    private readonly Lock _lock = new();
    private OutboundFrame[] _items;
    private readonly int _maxCapacity, _half, _highWater, _maxBytes;
    private readonly ChannelHub? _hub;
    private ManualResetValueTaskSourceCore<bool> _waiter;
    private int _head, _tail, _count, _queuedBytes;
    private bool _completed, _waiting, _wakeQueued;

    public OutboundQueue(int capacity, int maxBytes = int.MaxValue, ChannelHub? hub = null)
    {
        _maxCapacity = Math.Max(1, capacity);
        _items = new OutboundFrame[Math.Min(_maxCapacity, InitialQueueFrames)];
        _half = Math.Max(1, _maxCapacity >> 1);
        _highWater = Math.Max(1, (_maxCapacity * 3) >> 2);
        _maxBytes = maxBytes;
        _hub = hub;
        _waiter.RunContinuationsAsynchronously = false;
    }

    public int QueuedBytes => Volatile.Read(ref _queuedBytes);

    public bool TryEnqueue(in OutboundFrame frame, bool deferSignal, out bool addToWakeList, out bool hitHighWater)
    {
        addToWakeList = false;
        hitHighWater = false;
        var frameBytes = frame.Length;
        if (_hub is { } hub && !hub.TryReserveQueuedBytes(frameBytes))
        {
            return false;
        }

        var signalNow = false;
        var accepted = false;
        lock (_lock)
        {
            if (!_completed && _count < _maxCapacity && (_queuedBytes == 0 || _queuedBytes + frameBytes <= _maxBytes))
            {
                if (_count == _items.Length)
                {
                    GrowLocked();
                }

                _items[_tail] = frame;
                _tail = _tail + 1 == _items.Length ? 0 : _tail + 1;
                _count++;
                _queuedBytes += frameBytes;
                accepted = true;
                if (_waiting)
                {
                    if (!deferSignal || _count >= _half) { _waiting = _wakeQueued = false; signalNow = true; }
                    else if (!_wakeQueued) { _wakeQueued = addToWakeList = true; }
                }
                else if (_count >= _highWater && ((_count - _highWater) & 15) == 0) { hitHighWater = true; }
            }
        }

        if (!accepted)
        {
            _hub?.ReleaseQueuedBytes(frameBytes);
            return false;
        }

        if (signalNow) { _waiter.SetResult(true); }
        return true;
    }

    private void GrowLocked()
    {
        var nextCap = Math.Min(_maxCapacity, _items.Length * 2);
        var grown = new OutboundFrame[nextCap];
        var first = Math.Min(_count, _items.Length - _head);
        _items.AsSpan(_head, first).CopyTo(grown);
        var second = _count - first;
        if (second > 0)
        {
            _items.AsSpan(0, second).CopyTo(grown.AsSpan(first));
        }

        _items = grown;
        _head = 0;
        _tail = _count;
    }

    public void FlushSignal()
    {
        bool signal;
        lock (_lock)
        {
            _wakeQueued = false;
            signal = _waiting && (_count > 0 || _completed);
            if (signal) { _waiting = false; }
        }

        if (signal) { _waiter.SetResult(true); }
    }

    public void Complete()
    {
        bool signal, hasItems;
        lock (_lock)
        {
            if (_completed) { return; }
            _completed = true;
            _wakeQueued = false;
            signal = _waiting;
            hasItems = _count > 0;
            _waiting = false;
        }

        if (signal) { _waiter.SetResult(hasItems); }
    }

    public int TryDequeueBatch(Span<OutboundFrame> dst)
    {
        long released = 0;
        int n;
        lock (_lock)
        {
            n = Math.Min(_count, dst.Length);
            if (n == 0) { return 0; }
            var items = _items;
            var first = Math.Min(n, items.Length - _head);
            items.AsSpan(_head, first).CopyTo(dst);
            items.AsSpan(_head, first).Clear();
            var second = n - first;
            if (second > 0) { items.AsSpan(0, second).CopyTo(dst[first..]); items.AsSpan(0, second).Clear(); _head = second; }
            else { _head = _head + first == items.Length ? 0 : _head + first; }
            _count -= n;
            for (var i = 0; i < n; i++)
            {
                released += dst[i].Length;
            }

            _queuedBytes = Math.Max(0, _queuedBytes - (int)released);
        }

        if (released > 0)
        {
            _hub?.ReleaseQueuedBytes(released);
        }

        return n;
    }

    public void DrainAndRelease()
    {
        long released;
        lock (_lock)
        {
            _completed = true;
            _wakeQueued = false;
            released = _queuedBytes;
            _queuedBytes = 0;
            if (_count > 0)
            {
                Array.Clear(_items);
                _head = _tail = _count = 0;
            }

            if (_waiting)
            {
                _waiting = false;
                _waiter.SetResult(false);
            }
        }

        if (released > 0)
        {
            _hub?.ReleaseQueuedBytes(released);
        }
    }

    public ValueTask<bool> WaitToReadAsync()
    {
        lock (_lock)
        {
            if (_count > 0 || _completed) { return ValueTask.FromResult(_count > 0); }
            _waiter.Reset();
            _waiting = true;
            return new ValueTask<bool>(this, _waiter.Version);
        }
    }

    bool IValueTaskSource<bool>.GetResult(short token) => _waiter.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _waiter.GetStatus(token);
    void IValueTaskSource<bool>.OnCompleted(Action<object?> c, object? s, short t, ValueTaskSourceOnCompletedFlags f) => _waiter.OnCompleted(c, s, t, f);
}

internal readonly record struct WsFrameHeader(bool Fin, byte Rsv, byte Opcode, bool Masked, ulong PayloadLength, uint MaskKey, int HeaderLength);

internal static class ChannelWebSocketWire
{
    public static readonly byte[] PingFrame = [0x89, 0x00];

    [SuppressMessage("Security", "CA5350", Justification = "RFC 6455 mandates SHA-1 for Sec-WebSocket-Accept.")]
    public static bool TryCreateAcceptKey(StringValues keyValues, out string acceptKey)
    {
        acceptKey = string.Empty;
        Span<byte> decoded = stackalloc byte[24];
        Span<byte> combined = stackalloc byte[60];
        if (keyValues.Count != 1 || keyValues[0] is not { Length: 24 } key
            || !Convert.TryFromBase64String(key, decoded, out var written) || written != 16
            || Encoding.ASCII.GetBytes(key, combined) != 24) { return false; }
        "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"u8.CopyTo(combined[24..]);
        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(combined, hash);
        acceptKey = Convert.ToBase64String(hash);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetHeaderLength(int len) => len <= 125 ? 2 : (len <= ushort.MaxValue ? 4 : 10);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteTextHeader(Span<byte> dst, int len)
    {
        dst[0] = 0x81;
        if (len <= 125) { dst[1] = (byte)len; return 2; }
        if (len <= ushort.MaxValue) { dst[1] = 126; BinaryPrimitives.WriteUInt16BigEndian(dst[2..], (ushort)len); return 4; }
        dst[1] = 127;
        BinaryPrimitives.WriteUInt64BigEndian(dst[2..], (ulong)len);
        return 10;
    }

    public static int WriteCloseFrame(Span<byte> dst, ushort statusCode, string reason)
    {
        var max = Math.Min(123, dst.Length - 4);
        var n = reason.Length > 0 && max > 0 && Encoding.UTF8.TryGetBytes(reason, dst.Slice(4, max), out var len) ? len : 0;
        dst[0] = 0x88;
        dst[1] = (byte)(2 + n);
        BinaryPrimitives.WriteUInt16BigEndian(dst[2..], statusCode);
        return 4 + n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseHeader(ReadOnlySpan<byte> buf, out WsFrameHeader header)
    {
        header = default;
        if (buf.Length < 2) { return false; }
        var b0 = buf[0];
        var b1 = buf[1];
        var masked = (b1 & 0x80) != 0;
        var len7 = b1 & 0x7F;
        var lenEnd = len7 <= 125 ? 2 : (len7 == 126 ? 4 : 10);
        var hlen = lenEnd + (masked ? 4 : 0);
        if (buf.Length < hlen) { return false; }
        var plen = len7 <= 125 ? (ulong)len7 : len7 == 126 ? BinaryPrimitives.ReadUInt16BigEndian(buf[2..]) : BinaryPrimitives.ReadUInt64BigEndian(buf[2..]);
        var mask = masked ? Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref MemoryMarshal.GetReference(buf), lenEnd)) : 0;
        header = new WsFrameHeader((b0 & 0x80) != 0, (byte)(b0 & 0x70), (byte)(b0 & 0x0F), masked, plen, mask, hlen);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool UnmaskInPlace(Span<byte> payload, uint maskKey, int offset = 0)
    {
        var len = payload.Length;
        if (len == 0) { return true; }
        if (maskKey == 0) { return false; }
        var shift = offset & 3;
        if (shift != 0)
        {
            uint rot = 0;
            for (var j = 0; j < 4; j++) { Unsafe.Add(ref Unsafe.As<uint, byte>(ref rot), j) = Unsafe.Add(ref Unsafe.As<uint, byte>(ref maskKey), (j + shift) & 3); }
            maskKey = rot;
        }

        ref var start = ref MemoryMarshal.GetReference(payload);
        var i = 0;
        uint nonAscii = 0;
        if (Vector256.IsHardwareAccelerated && len >= 32)
        {
            var mv = Vector256.Create(maskKey).AsByte();
            var acc = Vector256<byte>.Zero;
            for (var lim = len - 32; i <= lim; i += 32)
            {
                var u = Vector256.LoadUnsafe(ref start, (nuint)i) ^ mv;
                acc |= u;
                Vector256.StoreUnsafe(u, ref start, (nuint)i);
            }

            nonAscii |= acc.ExtractMostSignificantBits();
        }
        else if (Vector128.IsHardwareAccelerated && len >= 16)
        {
            var mv = Vector128.Create(maskKey).AsByte();
            var acc = Vector128<byte>.Zero;
            for (var lim = len - 16; i <= lim; i += 16)
            {
                var u = Vector128.LoadUnsafe(ref start, (nuint)i) ^ mv;
                acc |= u;
                Vector128.StoreUnsafe(u, ref start, (nuint)i);
            }

            nonAscii |= acc.ExtractMostSignificantBits();
        }

        var m64 = ((ulong)maskKey << 32) | maskKey;
        ulong acc64 = 0;
        for (var lim = len - 8; i <= lim; i += 8)
        {
            ref var s = ref Unsafe.Add(ref start, i);
            var u = Unsafe.ReadUnaligned<ulong>(ref s) ^ m64;
            acc64 |= u;
            Unsafe.WriteUnaligned(ref s, u);
        }

        if ((acc64 & 0x8080808080808080UL) != 0) { nonAscii |= 1; }
        byte acc8 = 0;
        for (var m = 0; i < len; i++, m++)
        {
            var u = (byte)(Unsafe.Add(ref start, i) ^ Unsafe.Add(ref Unsafe.As<uint, byte>(ref maskKey), m & 3));
            acc8 |= u;
            Unsafe.Add(ref start, i) = u;
        }

        return (nonAscii | (uint)(acc8 & 0x80)) == 0;
    }
}

internal ref struct ParsedFrame
{
    public ReadOnlySpan<byte> Slot1Utf8, Slot2Utf8, EventUtf8, DataUtf8;
    public string? Slot1String, Slot2String, EventString;
    public int EventOffset, EventLength, DataOffset, DataLength;
    public bool HasSlot1, HasSlot2, HasEvent, EventSafeAscii, HasData;
}

internal readonly struct RelayBroadcastPayload(
    byte[] relayPrefix,
    byte[]? sourceBuffer,
    int eventOffset,
    int eventLength,
    byte[]? encodedEvent,
    int dataOffset,
    int dataLength,
    bool hasData)
{
    public byte[] RelayPrefix { get; } = relayPrefix;
    public byte[]? SourceBuffer { get; } = sourceBuffer;
    public int EventOffset { get; } = eventOffset;
    public int EventLength { get; } = eventLength;
    public byte[]? EncodedEvent { get; } = encodedEvent;
    public int DataOffset { get; } = dataOffset;
    public int DataLength { get; } = dataLength;
    public bool HasData { get; } = hasData;
}

internal sealed class RelayBroadcastSerializer : INatsSerialize<RelayBroadcastPayload>
{
    public static readonly RelayBroadcastSerializer Instance = new();

    public void Serialize(IBufferWriter<byte> bufferWriter, RelayBroadcastPayload value)
    {
        var eventSpan = value.EncodedEvent is { } enc
            ? enc.AsSpan()
            : value.SourceBuffer.AsSpan(value.EventOffset, value.EventLength);
        var dataSpan = value.HasData && value.SourceBuffer is not null
            ? value.SourceBuffer.AsSpan(value.DataOffset, value.DataLength)
            : default;
        ChannelFrameCodec.WriteRelayBroadcast(bufferWriter, value.RelayPrefix, eventSpan, dataSpan, value.HasData);
    }
}

internal sealed class RawBytesNatsSerializer : INatsSerialize<byte[]>
{
    public static readonly RawBytesNatsSerializer Instance = new();

    public void Serialize(IBufferWriter<byte> bufferWriter, byte[] value)
    {
        if (value is { Length: > 0 }) { bufferWriter.Write(value); }
    }
}

internal static class ChannelFrameCodec
{
    private const int SlabBytes = 65_536;
    private const int SlabMaxItemBytes = 4_096;
    private static ReadOnlySpan<byte> RelayNodePrefix => "{\"node\":\""u8;
    private static ReadOnlySpan<byte> RelayBroadcastMid => "\",\"kind\":\"broadcast\",\"event\":\""u8;
    private static ReadOnlySpan<byte> DataSep => "\",\"data\":"u8;
    private static ReadOnlySpan<byte> EndStrObj => "\"}"u8;

    public static bool TryParseCanonicalRelayBroadcast(
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> localNodeUtf8,
        out bool isSelf,
        out ReadOnlySpan<byte> eventUtf8,
        out ReadOnlySpan<byte> dataUtf8,
        out bool hasData)
    {
        isSelf = false;
        eventUtf8 = default;
        dataUtf8 = default;
        hasData = false;
        if (payload.Length < RelayNodePrefix.Length + 1 + RelayBroadcastMid.Length + 3 || !payload.StartsWith(RelayNodePrefix))
        {
            return false;
        }

        var pos = RelayNodePrefix.Length;
        var nodeRel = payload[pos..].IndexOf((byte)'"');
        if (nodeRel <= 0 || payload.Slice(pos, nodeRel).IndexOf((byte)'\\') >= 0)
        {
            return false;
        }

        if (payload.Slice(pos, nodeRel).SequenceEqual(localNodeUtf8))
        {
            isSelf = true;
            return true;
        }

        pos += nodeRel;
        if (!payload[pos..].StartsWith(RelayBroadcastMid))
        {
            return false;
        }

        pos += RelayBroadcastMid.Length;
        var evStart = pos;
        var evLimit = Math.Min(payload.Length, evStart + ChannelNames.MaxEventLength + 1);
        var evEnd = -1;
        for (var i = evStart; i < evLimit; i++)
        {
            var b = payload[i];
            if (b == (byte)'"')
            {
                evEnd = i;
                break;
            }

            if (b < 0x20 || b >= 0x7F || b is (byte)'\\' or (byte)'<' or (byte)'>' or (byte)'&' or (byte)'\'' or (byte)'+' or (byte)'`')
            {
                return false;
            }
        }

        if (evEnd <= evStart)
        {
            return false;
        }

        var ev = payload[evStart..evEnd];
        var tail = payload[evEnd..];
        if (tail.Length == 2 && tail[1] == (byte)'}')
        {
            eventUtf8 = ev;
            return true;
        }

        if (tail.Length > DataSep.Length + 2 && tail.StartsWith(DataSep) && tail[^1] == (byte)'}')
        {
            var data = tail[DataSep.Length..^1];
            if (data.SequenceEqual("null"u8))
            {
                eventUtf8 = ev;
                return true;
            }

            if (data.Length >= 2 && data[0] == (byte)'{' && data[^1] == (byte)'}')
            {
                eventUtf8 = ev;
                dataUtf8 = data;
                hasData = true;
                return true;
            }
        }

        return false;
    }

    public static bool TryParse(ReadOnlySpan<byte> payload, bool relay, out ParsedFrame result, ReadOnlySpan<byte> localNodeUtf8 = default, bool relayFastStop = false)
    {
        result = default;
        try
        {
            var reader = new Utf8JsonReader(payload, isFinalBlock: true, new JsonReaderState(new JsonReaderOptions { MaxDepth = ChannelsConfig.DefaultMaxJsonDepth }));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { return false; }
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { return !reader.Read(); }
                if (reader.TokenType != JsonTokenType.PropertyName) { return false; }
                var prop = MatchProp(ref reader, relay);
                if (!reader.Read()) { return false; }
                if (prop == 1)
                {
                    if (!ReadStringOrNull(ref reader, payload, out result.HasSlot1, out result.Slot1Utf8, out result.Slot1String, out _, out _)) { return false; }
                    if (relayFastStop && result.HasSlot1 && result.Slot1String is null && result.Slot1Utf8.SequenceEqual(localNodeUtf8)) { return true; }
                }
                else if (prop == 2)
                {
                    if (!ReadStringOrNull(ref reader, payload, out result.HasSlot2, out result.Slot2Utf8, out result.Slot2String, out _, out _)) { return false; }
                    if (relayFastStop && (!result.HasSlot2 || (result.Slot2String is null ? !result.Slot2Utf8.SequenceEqual("broadcast"u8) : result.Slot2String != ChannelRelayKinds.Broadcast))) { return true; }
                }
                else if (prop == 3)
                {
                    if (!ReadStringOrNull(ref reader, payload, out result.HasEvent, out result.EventUtf8, out result.EventString, out result.EventOffset, out result.EventLength)) { return false; }
                    result.EventSafeAscii = result.HasEvent && result.EventString is null && IsSafeJsonAscii(result.EventUtf8);
                    if (result.HasEvent && !result.EventSafeAscii && result.EventString is null) { result.EventString = Encoding.UTF8.GetString(result.EventUtf8); }
                }
                else if (prop == 4)
                {
                    if (reader.TokenType == JsonTokenType.Null) { result.HasData = false; result.DataUtf8 = default; result.DataOffset = 0; result.DataLength = 0; }
                    else
                    {
                        var start = (int)reader.TokenStartIndex;
                        reader.Skip();
                        var len = (int)reader.BytesConsumed - start;
                        result.DataOffset = start;
                        result.DataLength = len;
                        result.DataUtf8 = payload.Slice(start, len);
                        result.HasData = true;
                    }
                }
                else { reader.Skip(); }
            }

            return false;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { result = default; return false; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ChannelClientOp ParseOp(in ParsedFrame f) => !f.HasSlot1 ? ChannelClientOp.None
        : f.Slot1String is { } s ? s switch { ChannelOps.Broadcast => ChannelClientOp.Broadcast, ChannelOps.Subscribe => ChannelClientOp.Subscribe, ChannelOps.Unsubscribe => ChannelClientOp.Unsubscribe, ChannelOps.Track => ChannelClientOp.Track, ChannelOps.Untrack => ChannelClientOp.Untrack, _ => ChannelClientOp.None }
        : f.Slot1Utf8.SequenceEqual("broadcast"u8) ? ChannelClientOp.Broadcast
        : f.Slot1Utf8.SequenceEqual("subscribe"u8) ? ChannelClientOp.Subscribe
        : f.Slot1Utf8.SequenceEqual("unsubscribe"u8) ? ChannelClientOp.Unsubscribe
        : f.Slot1Utf8.SequenceEqual("track"u8) ? ChannelClientOp.Track
        : f.Slot1Utf8.SequenceEqual("untrack"u8) ? ChannelClientOp.Untrack : ChannelClientOp.None;

    public static OutboundFrame WriteBroadcastFrame(ref byte[]? slab, ref int slabOffset, byte[] prefix, ReadOnlySpan<byte> eventUtf8, bool eventSafeAscii, string? eventString, ReadOnlySpan<byte> rawData, bool hasData, bool useSlab = true)
    {
        var enc = eventSafeAscii ? eventUtf8 : JsonEncodedText.Encode(eventString!).EncodedUtf8Bytes;
        var jsonLen = prefix.Length + enc.Length + (hasData ? DataSep.Length + rawData.Length + 1 : 2);
        var hlen = ChannelWebSocketWire.GetHeaderLength(jsonLen);
        var total = hlen + jsonLen;
        byte[] buf;
        int off;
        if (useSlab && total <= SlabMaxItemBytes)
        {
            if (slab is null || slab.Length - slabOffset < total) { slab = GC.AllocateUninitializedArray<byte>(SlabBytes); slabOffset = 0; }
            buf = slab;
            off = slabOffset;
            slabOffset += total;
        }
        else { buf = GC.AllocateUninitializedArray<byte>(total); off = 0; }
        var dst = buf.AsSpan(off, total);
        var pos = Copy(dst, Copy(dst, ChannelWebSocketWire.WriteTextHeader(dst, jsonLen), prefix), enc);
        if (hasData) { dst[Copy(dst, Copy(dst, pos, DataSep), rawData)] = (byte)'}'; }
        else { Copy(dst, pos, EndStrObj); }
        return new OutboundFrame(buf, off, total, hlen);
    }

    internal static int RelayRecordOverhead(int prefixLength) =>
        prefixLength + Math.Max(EndStrObj.Length, DataSep.Length + 1) + 1;

    public static void WriteRelayBroadcast(IBufferWriter<byte> writer, byte[] relayPrefix, ReadOnlySpan<byte> encodedEvent, ReadOnlySpan<byte> rawData, bool hasData)
    {
        var total = relayPrefix.Length + encodedEvent.Length + (hasData ? DataSep.Length + rawData.Length + 1 : 2);
        var dst = writer.GetSpan(total);
        var pos = Copy(dst, Copy(dst, 0, relayPrefix), encodedEvent);
        if (hasData) { dst[Copy(dst, Copy(dst, pos, DataSep), rawData)] = (byte)'}'; }
        else { Copy(dst, pos, EndStrObj); }
        writer.Advance(total);
    }

    public static byte[] EncodeRelayBroadcast(byte[] relayPrefix, ReadOnlySpan<byte> eventUtf8, bool eventSafeAscii, string? eventString, ReadOnlySpan<byte> rawData, bool hasData)
    {
        var enc = eventSafeAscii ? eventUtf8 : JsonEncodedText.Encode(eventString!).EncodedUtf8Bytes;
        var total = relayPrefix.Length + enc.Length + (hasData ? DataSep.Length + rawData.Length + 1 : 2);
        var buf = GC.AllocateUninitializedArray<byte>(total);
        var dst = buf.AsSpan();
        var pos = Copy(dst, Copy(dst, 0, relayPrefix), enc);
        if (hasData) { dst[Copy(dst, Copy(dst, pos, DataSep), rawData)] = (byte)'}'; }
        else { Copy(dst, pos, EndStrObj); }
        return buf;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Copy(Span<byte> dst, int pos, ReadOnlySpan<byte> src) { src.CopyTo(dst[pos..]); return pos + src.Length; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ReadStringOrNull(scoped ref Utf8JsonReader reader, ReadOnlySpan<byte> payload, out bool has, out ReadOnlySpan<byte> utf8, out string? str, out int offset, out int length)
    {
        utf8 = default;
        str = null;
        offset = 0;
        length = 0;
        if (reader.TokenType == JsonTokenType.Null) { has = false; return true; }
        if (reader.TokenType != JsonTokenType.String) { has = false; return false; }
        has = true;
        if (!reader.ValueIsEscaped)
        {
            offset = (int)reader.TokenStartIndex + 1;
            length = reader.ValueSpan.Length;
            utf8 = payload.Slice(offset, length);
        }
        else { str = reader.GetString(); }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSafeJsonAscii(ReadOnlySpan<byte> utf8)
    {
        foreach (var b in utf8) { if (b < 0x20 || b >= 0x7F || b is (byte)'"' or (byte)'\\' or (byte)'<' or (byte)'>' or (byte)'&' or (byte)'\'' or (byte)'+' or (byte)'`') { return false; } }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchProp(ref Utf8JsonReader reader, bool relay)
    {
        if (!reader.ValueIsEscaped)
        {
            var s = reader.ValueSpan;
            return s.Length switch
            {
                2 when !relay && (s.SequenceEqual("op"u8) || EqAscii(s, "op"u8)) => 1,
                7 when !relay && (s.SequenceEqual("channel"u8) || EqAscii(s, "channel"u8)) => 2,
                4 when relay && (s.SequenceEqual("node"u8) || EqAscii(s, "node"u8)) => 1,
                4 when relay && (s.SequenceEqual("kind"u8) || EqAscii(s, "kind"u8)) => 2,
                5 when s.SequenceEqual("event"u8) || EqAscii(s, "event"u8) => 3,
                4 when s.SequenceEqual("data"u8) || EqAscii(s, "data"u8) => 4,
                _ => 0,
            };
        }

        var name = reader.GetString();
        return string.Equals(name, relay ? "node" : "op", StringComparison.OrdinalIgnoreCase) ? 1
            : string.Equals(name, relay ? "kind" : "channel", StringComparison.OrdinalIgnoreCase) ? 2
            : string.Equals(name, "event", StringComparison.OrdinalIgnoreCase) ? 3
            : string.Equals(name, "data", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EqAscii(ReadOnlySpan<byte> v, ReadOnlySpan<byte> lower)
    {
        for (var i = 0; i < lower.Length; i++) { if ((v[i] | 0x20) != lower[i]) { return false; } }
        return true;
    }
}
