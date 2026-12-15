using System.Buffers;
using System.Text.Json;
using System.Threading.Channels;
using NATS.Client.Core;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed partial class ChannelHub
{
    private const int MaxTtlSeconds = 300;
    private const int StackCopyLimit = 2_048;

    internal static readonly JsonElement NullElement = JsonElement.Parse("null");

    internal static JsonElement Present(JsonElement? data) =>
        data is { ValueKind: not JsonValueKind.Undefined } value ? value : NullElement;

    private int BeginRelay(ChannelTopic topic)
    {
        if (_relayNats is null || topic.Relay is not null || topic.RelayStarting || topic.Removed || _stopping.IsCancellationRequested)
        {
            return -1;
        }

        topic.RelayStarting = true;
        topic.RelayGeneration++;
        return topic.RelayGeneration;
    }

    private IAsyncDisposable? EndRelay(ChannelTopic topic)
    {
        var sub = topic.Relay;
        topic.Relay = null;
        topic.RelayStarting = false;
        topic.RelayGeneration++;
        topic.Remote.Clear();
        topic.IdleSince = _time.GetTimestamp();
        return sub;
    }

    private void DisposeRelay(IAsyncDisposable? sub)
    {
        if (sub is null)
        {
            return;
        }

        _ = DisposeRelayAsync(sub);
    }

    private async Task DisposeRelayAsync(IAsyncDisposable sub)
    {
        try
        {
            await sub.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogRelayFailed(_logger, "unsubscribe", ex);
        }
    }

    private async Task ConnectOwnedRelayAsync(NatsConnection owned, CancellationToken stoppingToken)
    {
        try
        {
            await owned.ConnectAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogRelayFailed(_logger, "connect", ex);
        }
    }

    private async Task RunRelayAsync(ChannelTopic topic, int generation)
    {
        if (_relayNats is not { } nats)
        {
            return;
        }

        if (nats is NatsConnection directConn)
        {
            await RunDirectRelayAsync(directConn, topic, generation).ConfigureAwait(false);
            return;
        }

        INatsSub<byte[]>? sub = null;
        try
        {
            var opts = new NatsSubOpts
            {
                ChannelOpts = new NatsSubChannelOpts
                {
                    Capacity = Math.Max(16_384, _config.RelayQueueMessages),
                    FullMode = BoundedChannelFullMode.Wait,
                },
            };
            sub = await nats.SubscribeCoreAsync(
                topic.Subject,
                queueGroup: null,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                opts: opts,
                cancellationToken: _stopping.Token).ConfigureAwait(false);
            bool keep;
            lock (_lock)
            {
                keep = !topic.Removed && topic.RelayGeneration == generation && topic.Relay is null;
                if (keep)
                {
                    topic.Relay = sub;
                    topic.RelayStarting = false;
                }
            }

            if (!keep)
            {
                await sub.DisposeAsync().ConfigureAwait(false);
                return;
            }

            Publish(topic.Subject, new ChannelRelayMessage(NodeId, ChannelRelayKinds.Sync));
            var reader = sub.Msgs;
            byte[]? relaySlab = null;
            var relaySlabOffset = 0;
            List<ChannelConnection> wakeList = [];
            var batchLimit = Math.Clamp(_config.SendQueueFrames / 4, 1, 128);
            while (await reader.WaitToReadAsync(_stopping.Token).ConfigureAwait(false))
            {
                var count = 0;
                try
                {
                    while (reader.TryRead(out var message))
                    {
                        if (message.Data is not { Length: > 0 } payload) { continue; }
                        HandleRelaySpan(topic, generation, payload, ref relaySlab, ref relaySlabOffset, wakeList);
                        if (++count >= batchLimit) { FlushRelayWakes(wakeList); count = 0; }
                    }
                }
                finally { FlushRelayWakes(wakeList); }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogRelayFailed(_logger, "subscribe", ex);
        }
        finally
        {
            lock (_lock)
            {
                if (topic.RelayGeneration == generation)
                {
                    topic.RelayStarting = false;
                    if (ReferenceEquals(topic.Relay, sub))
                    {
                        topic.Relay = null;
                    }
                }
            }
        }
    }

    private async Task RunDirectRelayAsync(NatsConnection nats, ChannelTopic topic, int generation)
    {
        ChannelRelaySubscription? sub = null;
        var attached = false;
        try
        {
            sub = new ChannelRelaySubscription(this, nats, topic, generation, _stopping.Token);
            await nats.AddSubAsync(sub, _stopping.Token).ConfigureAwait(false);
            bool keep;
            lock (_lock)
            {
                keep = !topic.Removed && topic.RelayGeneration == generation && topic.Relay is null;
                if (keep)
                {
                    topic.Relay = sub;
                    topic.RelayStarting = false;
                    attached = true;
                }
            }

            if (!keep)
            {
                await sub.DisposeAsync().ConfigureAwait(false);
                return;
            }

            Publish(topic.Subject, new ChannelRelayMessage(NodeId, ChannelRelayKinds.Sync));
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogRelayFailed(_logger, "subscribe", ex);
        }
        finally
        {
            if (!attached)
            {
                lock (_lock)
                {
                    if (topic.RelayGeneration == generation)
                    {
                        topic.RelayStarting = false;
                        if (ReferenceEquals(topic.Relay, sub))
                        {
                            topic.Relay = null;
                        }
                    }
                }
            }
        }
    }

    internal void HandleRelay(ChannelTopic topic, int generation, byte[] payload)
    {
        byte[]? slab = null;
        var offset = 0;
        HandleRelaySpan(topic, generation, payload, ref slab, ref offset, null, burstSub: null, allowFastCanonical: false);
    }

    private void HandleRelaySequence(
        ChannelTopic topic,
        int generation,
        in ReadOnlySequence<byte> payloadBuffer,
        ref byte[]? slab,
        ref int slabOffset,
        ref long lastBroadcastTicks,
        ChannelRelaySubscription subscription)
    {
        if (payloadBuffer.IsEmpty || topic.Removed || topic.RelayGeneration != generation)
        {
            return;
        }

        if (payloadBuffer.IsSingleSegment)
        {
            var span = payloadBuffer.FirstSpan;
            var now = _time.GetTimestamp();
            var burst = (now - lastBroadcastTicks) < _burstWindowTicks;
            lastBroadcastTicks = now;
            HandleRelaySpan(topic, generation, span, ref slab, ref slabOffset, null, burst ? subscription : null, allowFastCanonical: true);
            return;
        }

        var len = (int)payloadBuffer.Length;
        if (len <= StackCopyLimit)
        {
            Span<byte> stackBuf = stackalloc byte[len];
            payloadBuffer.CopyTo(stackBuf);
            var now = _time.GetTimestamp();
            var burst = (now - lastBroadcastTicks) < _burstWindowTicks;
            lastBroadcastTicks = now;
            HandleRelaySpan(topic, generation, stackBuf, ref slab, ref slabOffset, null, burst ? subscription : null, allowFastCanonical: true);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            payloadBuffer.CopyTo(rented);
            var span = rented.AsSpan(0, len);
            var now = _time.GetTimestamp();
            var burst = (now - lastBroadcastTicks) < _burstWindowTicks;
            lastBroadcastTicks = now;
            HandleRelaySpan(topic, generation, span, ref slab, ref slabOffset, null, burst ? subscription : null, allowFastCanonical: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void HandleRelaySpan(
        ChannelTopic topic,
        int generation,
        ReadOnlySpan<byte> payload,
        ref byte[]? slab,
        ref int slabOffset,
        List<ChannelConnection>? wakeList,
        ChannelRelaySubscription? burstSub = null,
        bool allowFastCanonical = false)
    {
        if (payload.Length >= _relaySelfPrefix.Length && payload.Slice(0, _relaySelfPrefix.Length).SequenceEqual(_relaySelfPrefix)) { return; }
        if (allowFastCanonical && ChannelFrameCodec.TryParseCanonicalRelayBroadcast(payload, _nodeIdUtf8, out var isSelf, out var fastEvent, out var fastData, out var fastHasData))
        {
            if (isSelf || topic.Removed || topic.RelayGeneration != generation) { return; }
            var receivers = topic.Subscribers;
            if (receivers.Length > 0)
            {
                var frame = ChannelFrameCodec.WriteBroadcastFrame(ref slab, ref slabOffset, topic.BroadcastPrefix, fastEvent, eventSafeAscii: true, eventString: null, fastData, fastHasData, useSlab: true);
                if (burstSub is not null) { burstSub.EnqueueBurst(receivers, in frame); }
                else if (wakeList is not null) { FanoutDeferred(receivers, in frame, null, wakeList); }
                else { Fanout(receivers, in frame, null); }
            }

            return;
        }

        if (!ChannelFrameCodec.TryParse(payload, relay: true, out var parsed, _nodeIdUtf8, relayFastStop: true)) { return; }
        if (parsed.HasSlot1 && (parsed.Slot1String is null
            ? (parsed.Slot1Utf8.Length == 0 || parsed.Slot1Utf8.SequenceEqual(_nodeIdUtf8))
            : (parsed.Slot1String.Length == 0 || string.Equals(parsed.Slot1String, NodeId, StringComparison.Ordinal)))) { return; }
        if (parsed.HasSlot1 && parsed.HasSlot2 && (parsed.Slot2String is null
            ? parsed.Slot2Utf8.SequenceEqual("broadcast"u8)
            : string.Equals(parsed.Slot2String, ChannelRelayKinds.Broadcast, StringComparison.Ordinal)))
        {
            if (!parsed.HasEvent || !(parsed.EventSafeAscii ? parsed.EventUtf8.Length is > 0 and <= ChannelNames.MaxEventLength : ChannelNames.IsValidEvent(parsed.EventString))
                || topic.Removed || topic.RelayGeneration != generation) { return; }
            var receivers = topic.Subscribers;
            if (receivers.Length > 0)
            {
                var frame = ChannelFrameCodec.WriteBroadcastFrame(ref slab, ref slabOffset, topic.BroadcastPrefix, parsed.EventUtf8, parsed.EventSafeAscii, parsed.EventString, parsed.DataUtf8, parsed.HasData, useSlab: true);
                if (burstSub is not null) { burstSub.EnqueueBurst(receivers, in frame); }
                else if (wakeList is not null) { FanoutDeferred(receivers, in frame, null, wakeList); }
                else { Fanout(receivers, in frame, null); }
            }

            return;
        }

        ChannelRelayMessage? message;
        try { message = JsonSerializer.Deserialize<ChannelRelayMessage>(payload, ServerJson.Options); }
        catch (JsonException) { return; }
        if (message is null || string.Equals(message.Node, NodeId, StringComparison.Ordinal) || message.Node is not { Length: > 0 }) { return; }
        if (message.Kind == ChannelRelayKinds.Broadcast)
        {
            if (!ChannelNames.IsValidEvent(message.Event) || topic.Removed || topic.RelayGeneration != generation) { return; }
            var receivers = topic.Subscribers;
            if (receivers.Length > 0)
            {
                var frame = OutboundFrame.CreatePreFramed(Serialize(new ChannelServerFrame(ChannelOps.Broadcast, topic.Name, message.Event, message.Data)));
                if (burstSub is not null) { burstSub.EnqueueBurst(receivers, in frame); }
                else { Fanout(receivers, in frame, null); }
            }

            return;
        }

        if (message.Kind == ChannelRelayKinds.Sync)
        {
            ChannelRelayMessage? state = null;
            lock (_lock) { if (!topic.Removed && topic.Local.Count > 0) { state = StateMessage(topic); } }
            if (state is not null) { Publish(topic.Subject, state); }
            return;
        }

        var expiresAt = _time.GetTimestamp() + (long)(Math.Clamp(message.TtlSeconds ?? TtlSeconds, 1, MaxTtlSeconds) * _time.TimestampFrequency);
        ChannelConnection[] targets;
        OutboundFrame presenceFrame;
        lock (_lock)
        {
            if (topic.Removed || topic.RelayGeneration != generation) { return; }
            var changed = message.Kind switch
            {
                ChannelRelayKinds.Track => ApplyTrack(topic, message, expiresAt),
                ChannelRelayKinds.Untrack => ApplyUntrack(topic, message),
                ChannelRelayKinds.State => ApplyState(topic, message, expiresAt),
                _ => false,
            };
            if (!changed || topic.Subscribers.Length == 0) { return; }
            targets = topic.Subscribers;
            presenceFrame = PresenceFrame(topic);
        }

        Fanout(targets, in presenceFrame, null);
    }

    private static void FlushRelayWakes(List<ChannelConnection> wakeList)
    {
        for (var i = 0; i < wakeList.Count; i++) { wakeList[i].FlushSignal(); }
        wakeList.Clear();
    }

    private bool ApplyTrack(ChannelTopic topic, ChannelRelayMessage message, long expiresAt)
    {
        if (message.Id is not { Length: > 0 and <= 64 } id || topic.Local.ContainsKey(id))
        {
            return false;
        }

        if (!topic.Remote.ContainsKey(id) && MemberCount(topic) >= _config.MaxPresencePerChannel * 4)
        {
            return false;
        }

        var data = Present(message.Data);
        topic.Remote[id] = new RemoteMember(message.Node, data, expiresAt);
        return true;
    }

    private static bool ApplyUntrack(ChannelTopic topic, ChannelRelayMessage message) =>
        message.Id is { Length: > 0 } id
        && topic.Remote.TryGetValue(id, out var member)
        && string.Equals(member.Node, message.Node, StringComparison.Ordinal)
        && topic.Remote.Remove(id);

    private bool ApplyState(ChannelTopic topic, ChannelRelayMessage message, long expiresAt)
    {
        var members = message.Members ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var changed = false;
        foreach (var member in members)
        {
            if (member.Id is not { Length: > 0 and <= 64 } id || topic.Local.ContainsKey(id) || !seen.Add(id))
            {
                continue;
            }

            if (!topic.Remote.TryGetValue(id, out var existing))
            {
                if (MemberCount(topic) >= _config.MaxPresencePerChannel * 4)
                {
                    continue;
                }

                changed = true;
            }
            else if (!string.Equals(existing.Data.GetRawText(), Present(member.Data).GetRawText(), StringComparison.Ordinal))
            {
                changed = true;
            }

            topic.Remote[id] = new RemoteMember(message.Node, Present(member.Data), expiresAt);
        }

        List<string>? gone = null;
        foreach (var (id, member) in topic.Remote)
        {
            if (string.Equals(member.Node, message.Node, StringComparison.Ordinal) && !seen.Contains(id))
            {
                (gone ??= []).Add(id);
            }
        }

        if (gone is not null)
        {
            foreach (var id in gone)
            {
                topic.Remote.Remove(id);
            }

            changed = true;
        }

        return changed;
    }

    private ValueTask PublishBroadcastRelay(string subject, byte[]? sourceBuffer, int payloadOffset, in ParsedFrame parsed)
    {
        if (_relayNats is NatsConnection nc
            && sourceBuffer is not null
            && Volatile.Read(ref _relayPending) == 0
            && nc.ConnectionState == NatsConnectionState.Open)
        {
            var encodedEvent = parsed.EventSafeAscii ? null : JsonEncodedText.Encode(parsed.EventString!).EncodedUtf8Bytes.ToArray();
            var payload = new RelayBroadcastPayload(
                _relayBroadcastPrefix,
                sourceBuffer,
                parsed.EventSafeAscii ? payloadOffset + parsed.EventOffset : 0,
                parsed.EventSafeAscii ? parsed.EventLength : 0,
                encodedEvent,
                parsed.HasData ? payloadOffset + parsed.DataOffset : 0,
                parsed.HasData ? parsed.DataLength : 0,
                parsed.HasData);
            try
            {
                return nc.PublishAsync(
                    subject,
                    payload,
                    headers: null,
                    replyTo: null,
                    serializer: RelayBroadcastSerializer.Instance,
                    opts: null,
                    cancellationToken: _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return ValueTask.CompletedTask;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _relayDropped);
                LogRelayFailed(_logger, "publish", ex);
                return ValueTask.CompletedTask;
            }
        }

        PublishRaw(subject, ChannelFrameCodec.EncodeRelayBroadcast(_relayBroadcastPrefix, parsed.EventUtf8, parsed.EventSafeAscii, parsed.EventString, parsed.DataUtf8, parsed.HasData));
        return ValueTask.CompletedTask;
    }

    internal async ValueTask AwaitRelayWriteAsync(ValueTask write)
    {
        try
        {
            await write.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _relayDropped);
            LogRelayFailed(_logger, "publish", ex);
        }
    }

    private async Task AwaitRelayWriteTaskAsync(ValueTask write) =>
        await AwaitRelayWriteAsync(write).ConfigureAwait(false);

    private void Publish(string subject, ChannelRelayMessage message)
    {
        if (_relayNats is null)
        {
            return;
        }

        PublishRaw(subject, JsonSerializer.SerializeToUtf8Bytes(message, ServerJson.Options));
    }

    private void PublishRaw(string subject, byte[] payload)
    {
        if (_relayNats is null)
        {
            return;
        }

        if (_relayNats is NatsConnection nc
            && Volatile.Read(ref _relayPending) == 0
            && nc.ConnectionState == NatsConnectionState.Open)
        {
            try
            {
                var vt = nc.PublishAsync(
                    subject,
                    payload,
                    headers: null,
                    replyTo: null,
                    serializer: RawBytesNatsSerializer.Instance,
                    opts: null,
                    cancellationToken: _stopping.Token);
                if (!vt.IsCompletedSuccessfully)
                {
                    _ = AwaitRelayWriteTaskAsync(vt);
                }

                return;
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _relayDropped);
                LogRelayFailed(_logger, "publish", ex);
                return;
            }
        }

        Interlocked.Increment(ref _relayPending);
        if (!_relay.Writer.TryWrite(new RelayOutbound(subject, payload)))
        {
            Interlocked.Decrement(ref _relayPending);
            Interlocked.Increment(ref _relayDropped);
        }
    }

    private async Task PumpRelayAsync(INatsConnection nats, CancellationToken stoppingToken)
    {
        var reader = _relay.Reader;
        while (await WaitAsync(reader, stoppingToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var item))
            {
                try
                {
                    await nats.PublishAsync(
                        item.Subject,
                        item.Payload,
                        headers: null,
                        replyTo: null,
                        serializer: RawBytesNatsSerializer.Instance,
                        opts: null,
                        cancellationToken: stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _relayDropped);
                    LogRelayFailed(_logger, "publish", ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _relayPending);
                }
            }
        }
    }

    private static async ValueTask<bool> WaitAsync(ChannelReader<RelayOutbound> reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(EventId = 7702, Level = LogLevel.Warning, Message = "Channel relay {Operation} failed")]
    private static partial void LogRelayFailed(ILogger logger, string operation, Exception exception);

    private sealed class ChannelRelaySubscription(
        ChannelHub hub,
        NatsConnection connection,
        ChannelTopic topic,
        int generation,
        CancellationToken cancellationToken)
        : NatsSubBase(connection, connection.SubscriptionManager, topic.Subject, queueGroup: null, opts: null, cancellationToken), IAsyncDisposable
    {
        private readonly Lock _wakeLock = new();
        private readonly List<ChannelConnection> _wakeList = [];
        private readonly int _batchLimit = Math.Clamp(hub._config.SendQueueFrames / 4, 1, 128);
        private byte[]? _slab;
        private int _slabOffset;
        private long _lastBroadcastTicks;
        private int _batchCount;
        private bool _flushQueued;

        protected override ValueTask ReceiveInternalAsync(
            string subject,
            string? replyTo,
            ReadOnlySequence<byte>? headersBuffer,
            ReadOnlySequence<byte> payloadBuffer)
        {
            hub.HandleRelaySequence(topic, generation, in payloadBuffer, ref _slab, ref _slabOffset, ref _lastBroadcastTicks, this);
            return ValueTask.CompletedTask;
        }

        internal void EnqueueBurst(ChannelConnection[] receivers, in OutboundFrame frame)
        {
            bool flushNow;
            var scheduleFlush = false;
            lock (_wakeLock)
            {
                FanoutDeferred(receivers, in frame, null, _wakeList);
                flushNow = ++_batchCount >= _batchLimit;
                if (flushNow)
                {
                    _batchCount = 0;
                }
                else if (!_flushQueued && _wakeList.Count > 0)
                {
                    _flushQueued = true;
                    scheduleFlush = true;
                }
            }

            if (flushNow)
            {
                FlushWakes();
            }
            else if (scheduleFlush)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static sub => sub.FlushWakes(), this, preferLocal: false);
            }
        }

        private void FlushWakes()
        {
            ChannelConnection? single = null;
            ChannelConnection[]? toWake = null;
            var count = 0;
            lock (_wakeLock)
            {
                _flushQueued = false;
                _batchCount = 0;
                count = _wakeList.Count;
                if (count == 1)
                {
                    single = _wakeList[0];
                    _wakeList.Clear();
                }
                else if (count > 1)
                {
                    toWake = ArrayPool<ChannelConnection>.Shared.Rent(count);
                    _wakeList.CopyTo(toWake);
                    _wakeList.Clear();
                }
            }

            if (single is not null)
            {
                single.FlushSignal();
                return;
            }

            if (toWake is null)
            {
                return;
            }

            try
            {
                for (var i = 0; i < count; i++)
                {
                    toWake[i].FlushSignal();
                }
            }
            finally
            {
                ArrayPool<ChannelConnection>.Shared.Return(toWake, clearArray: true);
            }
        }

        protected override void TryComplete() => FlushWakes();
    }
}
