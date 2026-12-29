using System.Buffers;
using System.Text.Unicode;
using NATS.Client.Core;

namespace TerraScale.Server.Features.Channels;

internal readonly record struct RelayFrameSlice(int EventOffset, int EventLength, int DataOffset, int DataLength)
{
    public static RelayFrameSlice From(int offset, in ParsedFrame parsed) =>
        new(offset + parsed.EventOffset, parsed.EventLength, offset + parsed.DataOffset, parsed.DataLength);
}

internal readonly record struct RelayBroadcastBatch(byte[] Prefix, byte[] Source, RelayFrameSlice[] Frames, int Count)
{
    internal const int MaxFrames = 32;
    internal const int MaxBytes = 16_384;
    internal const byte Separator = 0x1e;
}

internal sealed class RelayBatchSerializer : INatsSerialize<RelayBroadcastBatch>
{
    public static readonly RelayBatchSerializer Instance = new();

    public void Serialize(IBufferWriter<byte> writer, RelayBroadcastBatch value)
    {
        foreach (var frame in value.Frames.AsSpan(0, value.Count))
        {
            writer.GetSpan(1)[0] = RelayBroadcastBatch.Separator;
            writer.Advance(1);
            ChannelFrameCodec.WriteRelayBroadcast(writer, value.Prefix, value.Source.AsSpan(frame.EventOffset, frame.EventLength),
                value.Source.AsSpan(frame.DataOffset, frame.DataLength), frame.DataLength > 0);
        }
    }
}

public sealed partial class ChannelConnection
{
    private RelayFrameSlice[]? _relaySlices;

    private bool BroadcastLocal(ChannelTopic topic, in ParsedFrame parsed, bool deferWakes) =>
        ChannelHub.BroadcastLocal(topic, this, _hub, ref _txSlab, ref _txSlabOffset, deferWakes ? _wakeList : null, in parsed);

    private bool TryGroupBroadcasts(ChannelTopic topic, byte[] buffer, int payloadOffset, in ParsedFrame first,
        int end, ref int cursor, out ValueTask relayWrite, out bool yieldNow)
    {
        relayWrite = ValueTask.CompletedTask;
        yieldNow = false;
        var overhead = _hub.BroadcastOverhead;
        var budget = RelayBroadcastBatch.MaxBytes - overhead - first.EventLength - first.DataLength;
        var limit = Math.Min(_batchLimit, RelayBroadcastBatch.MaxFrames);
        var count = 1;
        while (count < limit && _tokens >= 1 && cursor < end && Volatile.Read(ref _close) is null)
        {
            if (!TryReadTextHeader(buffer.AsSpan(cursor, end - cursor), out var header)) { break; }
            var length = (int)header.PayloadLength;
            if (budget < overhead + length) { break; }
            var offset = cursor + header.HeaderLength;
            var payload = buffer.AsSpan(offset, length);
            var ascii = ChannelWebSocketWire.UnmaskInPlace(payload, header.MaskKey);
            if ((!ascii && !Utf8.IsValid(payload))
                || !ChannelFrameCodec.TryParse(payload, relay: false, out var next)
                || !next.HasSlot2 || next.Slot2String is not null || !next.Slot2Utf8.SequenceEqual(topic.NameUtf8)
                || !next.HasEvent || !next.EventSafeAscii || next.EventUtf8.Length is 0 or > ChannelNames.MaxEventLength
                || ChannelFrameCodec.ParseOp(in next) != ChannelClientOp.Broadcast)
            {
                ChannelWebSocketWire.UnmaskInPlace(payload, header.MaskKey);
                break;
            }

            var slices = _relaySlices ??= new RelayFrameSlice[RelayBroadcastBatch.MaxFrames];
            if (count == 1)
            {
                slices[0] = RelayFrameSlice.From(payloadOffset, in first);
                _hub.RecordProjectInboundOp(Scope, payloadOffset >= 0 ? first.EventLength + first.DataLength : 0);
                yieldNow = BroadcastLocal(topic, in first, true);
            }

            _tokens -= 1;
            slices[count++] = RelayFrameSlice.From(offset, in next);
            _hub.RecordProjectInboundOp(Scope, length);
            budget -= overhead + next.EventLength + next.DataLength;
            cursor = offset + length;
            yieldNow |= BroadcastLocal(topic, in next, true);
            if (yieldNow) { break; }
        }
        if (count == 1) { return false; }
        if (_wakeList.Count != 0) { FlushWakes(); }
        relayWrite = _hub.PublishBatch(topic.Subject, buffer, _relaySlices!, count);
        return true;
    }
}

public sealed partial class ChannelHub
{
    internal bool CanPublishDirect
    {
        get
        {
            lock (_relayOrderLock)
            {
                return _relayNats is NatsConnection { ConnectionState: NatsConnectionState.Open } && !_relayDraining && _relayPending == 0;
            }
        }
    }

    internal int BroadcastOverhead => ChannelFrameCodec.RelayRecordOverhead(_relayBroadcastPrefix.Length);

    internal ValueTask PublishBatch(string subject, byte[] source, RelayFrameSlice[] frames, int count) =>
        PublishDirect(subject, new RelayBroadcastBatch(_relayBroadcastPrefix, source, frames, count), RelayBatchSerializer.Instance, count);

    private ValueTask PublishDirect<T>(string subject, T payload, INatsSerialize<T> serializer, int count)
    {
        try
        {
            var send = _relayNats!.PublishAsync(subject, payload, headers: null, replyTo: null, serializer: serializer,
                opts: null, cancellationToken: _stopping.Token);
            return count == 1 || send.IsCompletedSuccessfully ? send : AwaitRelayWriteAsync(send, count);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return ValueTask.CompletedTask;
        }
        catch (Exception ex)
        {
            Interlocked.Add(ref _relayDropped, count);
            LogRelayFailed(_logger, "publish", ex);
            return ValueTask.CompletedTask;
        }
    }

    private void DispatchBatch(ChannelTopic topic, int generation, ReadOnlySpan<byte> payload, ref byte[]? slab,
        ref int slabOffset, List<ChannelConnection>? wakeList, bool allowFastCanonical)
    {
        if (payload.Length > RelayBroadcastBatch.MaxBytes) { return; }
        var pending = wakeList ?? new List<ChannelConnection>(1);
        try
        {
            var count = 0;
            var records = payload[1..];
            foreach (var segment in records.Split(RelayBroadcastBatch.Separator))
            {
                if (++count > RelayBroadcastBatch.MaxFrames) { return; }
                var message = records[segment];
                if (!message.IsEmpty)
                {
                    HandleRelayFrame(topic, generation, message, ref slab, ref slabOffset, pending, null, allowFastCanonical);
                }
            }
        }
        finally
        {
            if (wakeList is null) { FlushRelayWakes(pending); }
        }
    }
}
