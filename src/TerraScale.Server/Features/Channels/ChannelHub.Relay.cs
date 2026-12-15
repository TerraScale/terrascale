using System.Text.Json;
using NATS.Client.Core;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed partial class ChannelHub
{
    private const int MaxTtlSeconds = 300;

    internal static readonly JsonElement NullElement = JsonElement.Parse("null");

    internal static JsonElement Present(JsonElement? data) =>
        data is { ValueKind: not JsonValueKind.Undefined } value ? value : NullElement;

    private int BeginRelay(ChannelTopic topic)
    {
        if (_nats is null || topic.Relay is not null || topic.RelayStarting || topic.Removed || _stopping.IsCancellationRequested)
        {
            return -1;
        }

        topic.RelayStarting = true;
        topic.RelayGeneration++;
        return topic.RelayGeneration;
    }

    private INatsSub<byte[]>? EndRelay(ChannelTopic topic)
    {
        var sub = topic.Relay;
        topic.Relay = null;
        topic.RelayStarting = false;
        topic.RelayGeneration++;
        topic.Remote.Clear();
        topic.IdleSince = _time.GetTimestamp();
        return sub;
    }

    private void DisposeRelay(INatsSub<byte[]>? sub)
    {
        if (sub is null)
        {
            return;
        }

        _ = DisposeRelayAsync(sub);
    }

    private async Task DisposeRelayAsync(INatsSub<byte[]> sub)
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

    private async Task RunRelayAsync(ChannelTopic topic, int generation)
    {
        if (_nats is not { } nats)
        {
            return;
        }

        INatsSub<byte[]>? sub = null;
        try
        {
            sub = await nats.SubscribeCoreAsync(
                topic.Subject,
                queueGroup: null,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                opts: null,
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
            var batchLimit = Math.Clamp(_config.SendQueueFrames / 4, 1, 64);
            while (await reader.WaitToReadAsync(_stopping.Token).ConfigureAwait(false))
            {
                var count = 0;
                try
                {
                    while (reader.TryRead(out var message))
                    {
                        if (message.Data is not { Length: > 0 } payload) { continue; }
                        HandleRelay(topic, generation, payload, ref relaySlab, ref relaySlabOffset, wakeList);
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

    internal void HandleRelay(ChannelTopic topic, int generation, byte[] payload)
    {
        byte[]? slab = null;
        var offset = 0;
        HandleRelay(topic, generation, payload, ref slab, ref offset, null);
    }

    private void HandleRelay(ChannelTopic topic, int generation, byte[] payload, ref byte[]? slab, ref int slabOffset, List<ChannelConnection>? wakeList)
    {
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
                var frame = ChannelFrameCodec.WriteBroadcastFrame(ref slab, ref slabOffset, topic.BroadcastPrefix, parsed.EventUtf8, parsed.EventSafeAscii, parsed.EventString, parsed.DataUtf8, parsed.HasData, useSlab: wakeList is not null);
                if (wakeList is not null) { FanoutDeferred(receivers, in frame, null, wakeList); }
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
            if (receivers.Length > 0) { var frame = OutboundFrame.CreatePreFramed(Serialize(new ChannelServerFrame(ChannelOps.Broadcast, topic.Name, message.Event, message.Data))); Fanout(receivers, in frame, null); }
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

    private void Publish(string subject, ChannelRelayMessage message)
    {
        if (_nats is null)
        {
            return;
        }

        PublishRaw(subject, JsonSerializer.SerializeToUtf8Bytes(message, ServerJson.Options));
    }

    private void PublishRaw(string subject, byte[] payload)
    {
        if (_nats is null)
        {
            return;
        }

        if (!_relay.Writer.TryWrite(new RelayOutbound(subject, payload)))
        {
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
                        serializer: NatsDefaultSerializer<byte[]>.Default,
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
            }
        }
    }

    private static async ValueTask<bool> WaitAsync(System.Threading.Channels.ChannelReader<RelayOutbound> reader, CancellationToken cancellationToken)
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
}
