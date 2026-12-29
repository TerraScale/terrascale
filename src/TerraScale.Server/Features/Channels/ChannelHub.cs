using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NATS.Client.Core;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public readonly record struct ChannelRefused(string Code, string Message);

internal readonly record struct RemoteMember(string Node, JsonElement Data, long ExpiresAt);

internal readonly record struct RelayOutbound(string Subject, byte[] Payload);

internal sealed class ChannelTopic(ChannelScope scope, string name, string subject)
{
    private ChannelConnection[] _subscribers = [];
    private long _published;
    private int _relayGeneration;
    private bool _removed;

    public ChannelScope Scope { get; } = scope;

    public string Name { get; } = name;

    public string Subject { get; } = subject;

    public byte[] NameUtf8 { get; } = Encoding.UTF8.GetBytes(name);

    public byte[] BroadcastPrefix { get; } = Encoding.UTF8.GetBytes($"{{\"op\":\"broadcast\",\"channel\":\"{name}\",\"event\":\"");

    public OutboundFrame SubscribedFrame { get; } = OutboundFrame.CreatePreFramed(Encoding.UTF8.GetBytes($"{{\"op\":\"subscribed\",\"channel\":\"{name}\"}}"));

    public ChannelConnection[] Subscribers { get => Volatile.Read(ref _subscribers); set => Volatile.Write(ref _subscribers, value); }

    public Dictionary<string, JsonElement> Local { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, RemoteMember> Remote { get; } = new(StringComparer.Ordinal);

    public long Published => Interlocked.Read(ref _published);

    public void IncrementPublished() => Interlocked.Increment(ref _published);

    public long IdleSince { get; set; }

    public IAsyncDisposable? Relay { get; set; }

    public bool RelayStarting { get; set; }

    public int RelayGeneration { get => Volatile.Read(ref _relayGeneration); set => Volatile.Write(ref _relayGeneration, value); }

    public bool Removed { get => Volatile.Read(ref _removed); set => Volatile.Write(ref _removed, value); }
}

public sealed partial class ChannelHub : BackgroundService
{
    private const string TopicSeparator = "\u001e";
    private const int RelayBufferSize = 262_144;

    private readonly ChannelsConfig _config;
    private readonly TimeProvider _time;
    private readonly ILogger<ChannelHub> _logger;
    private readonly INatsConnection? _nats;
    private readonly INatsConnection? _relayNats;
    private readonly NatsConnection? _ownedNats;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ChannelTopic> _topics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _scopeCounts = new(StringComparer.Ordinal);
    private readonly Channel<RelayOutbound> _relay;
    private readonly CancellationTokenSource _stopping = new();
    private readonly byte[] _nodeIdUtf8;
    private readonly byte[] _relaySelfPrefix;
    private readonly byte[] _relayBroadcastPrefix;
    private readonly long _burstWindowTicks;
    private int _connections;
    private int _relayPending;
    private long _relayDropped;
    private long _reportedDrops;
    private long _slowConsumers;

    public ChannelHub(ChannelsConfig config, TimeProvider time, ILogger<ChannelHub> logger, INatsConnection? nats = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _config = config;
        _time = time;
        _logger = logger;
        _nats = nats;
        if (nats is NatsConnection nc && (nc.Opts.Echo || nc.Opts.WriterBufferSize < RelayBufferSize || nc.Opts.ReaderBufferSize < RelayBufferSize))
        {
            var relayName = string.IsNullOrEmpty(nc.Opts.Name) ? "terrascale-channels" : string.Concat(nc.Opts.Name, "-channels");
            _ownedNats = new NatsConnection(nc.Opts with
            {
                Echo = false,
                WriterBufferSize = Math.Max(nc.Opts.WriterBufferSize, RelayBufferSize),
                ReaderBufferSize = Math.Max(nc.Opts.ReaderBufferSize, RelayBufferSize),
                Name = relayName,
            });
            _relayNats = _ownedNats;
        }
        else
        {
            _relayNats = nats;
        }

        _nodeIdUtf8 = Encoding.UTF8.GetBytes(NodeId);
        _relaySelfPrefix = Encoding.UTF8.GetBytes($"{{\"node\":\"{NodeId}\"");
        _relayBroadcastPrefix = Encoding.UTF8.GetBytes($"{{\"node\":\"{NodeId}\",\"kind\":\"broadcast\",\"event\":\"");
        _burstWindowTicks = Math.Max(1L, time.TimestampFrequency / 20_000);
        _relay = Channel.CreateBounded<RelayOutbound>(new BoundedChannelOptions(config.RelayQueueMessages)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public ChannelsConfig Config => _config;

    public string NodeId { get; } = Ulid.NewUlid().ToString().ToLowerInvariant();

    public bool RelayEnabled => _nats is not null;

    public int Connections => Volatile.Read(ref _connections);

    public long RelayDropped => Interlocked.Read(ref _relayDropped);

    internal void RecordSlowConsumer() => Interlocked.Increment(ref _slowConsumers);

    private void ReportDeliveryPressure()
    {
        var closed = Interlocked.Exchange(ref _slowConsumers, 0);
        var total = RelayDropped;
        var lost = total - _reportedDrops;
        _reportedDrops = total;
        if (closed != 0 || lost != 0)
        {
            LogDeliveryPressure(_logger, closed, lost);
        }
    }

    public CancellationToken Stopping => _stopping.Token;

    public bool TryAcquireConnection()
    {
        while (true)
        {
            var current = Volatile.Read(ref _connections);
            if (current >= _config.MaxConnections || _stopping.IsCancellationRequested)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _connections, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void ReleaseConnection() => Interlocked.Decrement(ref _connections);

    public IReadOnlyList<ChannelStats> List(ChannelScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var prefix = scope.Key + TopicSeparator;
        var stats = new List<ChannelStats>();
        lock (_lock)
        {
            foreach (var (key, topic) in _topics)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    stats.Add(new ChannelStats(topic.Name, topic.Subscribers.Length, MemberCount(topic), topic.Published));
                }
            }
        }

        stats.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return stats;
    }

    internal ChannelRefused? Subscribe(ChannelConnection connection, string name, out ChannelTopic? subscribed)
    {
        var start = -1;
        ChannelTopic? topic;
        lock (_lock)
        {
            if (!TryGetOrCreate(connection.Scope, name, out topic, out var refused))
            {
                subscribed = null;
                return refused;
            }

            connection.TryEnqueue(topic.SubscribedFrame);
            if (Array.IndexOf(topic.Subscribers, connection) < 0)
            {
                topic.Subscribers = [.. topic.Subscribers, connection];
                if (MemberCount(topic) > 0)
                {
                    connection.TryEnqueue(PresenceFrame(topic));
                }

                start = BeginRelay(topic);
            }
        }

        subscribed = topic;
        if (start >= 0)
        {
            _ = RunRelayAsync(topic, start);
        }

        return null;
    }

    internal void Unsubscribe(ChannelConnection connection, string name)
    {
        IAsyncDisposable? stopped = null;
        ChannelConnection[] targets = [];
        OutboundFrame? presence = null;
        string? subject = null;
        lock (_lock)
        {
            if (!_topics.TryGetValue(TopicKey(connection.Scope, name), out var topic) || Array.IndexOf(topic.Subscribers, connection) < 0)
            {
                return;
            }

            topic.Subscribers = [.. topic.Subscribers.Where(existing => !ReferenceEquals(existing, connection))];
            if (topic.Local.Remove(connection.Id))
            {
                subject = topic.Subject;
                targets = topic.Subscribers;
                presence = targets.Length > 0 ? PresenceFrame(topic) : null;
            }

            if (topic.Subscribers.Length == 0)
            {
                stopped = EndRelay(topic);
            }
        }

        if (presence is { } frame)
        {
            Fanout(targets, in frame, null);
        }

        if (subject is not null)
        {
            Publish(subject, new ChannelRelayMessage(NodeId, ChannelRelayKinds.Untrack, Id: connection.Id));
        }

        DisposeRelay(stopped);
    }

    internal static bool BroadcastLocal(
        ChannelTopic topic,
        ChannelConnection sender,
        ref byte[]? slab,
        ref int slabOffset,
        List<ChannelConnection>? wakeList,
        in ParsedFrame parsed)
    {
        topic.IncrementPublished();
        var targets = topic.Subscribers;
        var hitHighWater = false;
        if (targets.Length > 1 || (targets.Length == 1 && !ReferenceEquals(targets[0], sender)))
        {
            var frame = ChannelFrameCodec.WriteBroadcastFrame(ref slab, ref slabOffset, topic.BroadcastPrefix, parsed.EventUtf8, parsed.EventSafeAscii, parsed.EventString, parsed.DataUtf8, parsed.HasData);
            hitHighWater = wakeList is not null
                ? FanoutDeferred(targets, in frame, sender, wakeList)
                : Fanout(targets, in frame, sender);
        }

        return hitHighWater;
    }

    internal bool Broadcast(ChannelScope scope, string name, string eventName, JsonElement? data, ChannelConnection? sender)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var hasData = data is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) };
        var rawData = hasData ? JsonMarshal.GetRawUtf8Value(data!.Value) : default;
        ChannelConnection[] targets = [];
        byte[]? prefix = null;
        string? subject = null;
        lock (_lock)
        {
            if (TryGetOrCreate(scope, name, out var topic, out _))
            {
                topic.IncrementPublished();
                targets = topic.Subscribers;
                prefix = topic.BroadcastPrefix;
                subject = topic.Subject;
            }
        }

        if (targets.Length > 0 && prefix is not null)
        {
            byte[]? slab = null;
            var offset = 0;
            var frame = ChannelFrameCodec.WriteBroadcastFrame(ref slab, ref offset, prefix, default, false, eventName, rawData, hasData, useSlab: false);
            Fanout(targets, in frame, sender);
        }

        if (_relayNats is not null)
        {
            PublishRaw(subject ?? scope.Subject(_config.SubjectPrefix, name), ChannelFrameCodec.EncodeRelayBroadcast(_relayBroadcastPrefix, default, false, eventName, rawData, hasData));
        }

        return true;
    }

    public bool Broadcast(ChannelScope scope, string name, string eventName, JsonElement? data) =>
        Broadcast(scope, name, eventName, data, null);

    internal ChannelRefused? Track(ChannelConnection connection, string name, JsonElement data)
    {
        ChannelConnection[] targets;
        OutboundFrame presence;
        string subject;
        lock (_lock)
        {
            if (!_topics.TryGetValue(TopicKey(connection.Scope, name), out var topic) || Array.IndexOf(topic.Subscribers, connection) < 0)
            {
                return new ChannelRefused("not_subscribed", $"Subscribe to '{name}' before tracking presence.");
            }

            if (!topic.Local.ContainsKey(connection.Id) && !topic.Remote.ContainsKey(connection.Id) && MemberCount(topic) >= _config.MaxPresencePerChannel)
            {
                return new ChannelRefused("presence_limit", $"Channel '{name}' already tracks {_config.MaxPresencePerChannel} members.");
            }

            topic.Local[connection.Id] = data;
            presence = PresenceFrame(topic);
            targets = topic.Subscribers;
            subject = topic.Subject;
        }

        Fanout(targets, in presence, null);
        Publish(subject, new ChannelRelayMessage(NodeId, ChannelRelayKinds.Track, Data: data, Id: connection.Id, TtlSeconds: TtlSeconds));
        return null;
    }

    internal void Untrack(ChannelConnection connection, string name)
    {
        ChannelConnection[] targets;
        OutboundFrame presence;
        string subject;
        lock (_lock)
        {
            if (!_topics.TryGetValue(TopicKey(connection.Scope, name), out var topic) || !topic.Local.Remove(connection.Id))
            {
                return;
            }

            presence = PresenceFrame(topic);
            targets = topic.Subscribers;
            subject = topic.Subject;
        }

        Fanout(targets, in presence, null);
        Publish(subject, new ChannelRelayMessage(NodeId, ChannelRelayKinds.Untrack, Id: connection.Id));
    }

    internal static byte[] Serialize(ChannelServerFrame frame) =>
        JsonSerializer.SerializeToUtf8Bytes(frame, ServerJson.Options);

    internal static byte[] ErrorFrame(string channel, string code, string message) =>
        Serialize(new ChannelServerFrame(ChannelOps.Error, channel, Code: code, Message: message));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var linked = stoppingToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), _stopping);
        if (_ownedNats is { } owned)
        {
            _ = ConnectOwnedRelayAsync(owned, stoppingToken);
        }

        var pump = _relayNats is null ? Task.CompletedTask : PumpRelayAsync(_relayNats, stoppingToken);
        using var timer = new PeriodicTimer(_config.PresenceRefresh, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    ReportDeliveryPressure();
                    Tick();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogTickFailed(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        _relay.Writer.TryComplete();
        await pump.ConfigureAwait(false);
        ReportDeliveryPressure();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        List<IAsyncDisposable> relays = [];
        lock (_lock)
        {
            foreach (var topic in _topics.Values)
            {
                if (EndRelay(topic) is { } sub)
                {
                    relays.Add(sub);
                }
            }
        }

        foreach (var sub in relays)
        {
            DisposeRelay(sub);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_ownedNats is { } owned)
        {
            try
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogRelayFailed(_logger, "dispose", ex);
            }
        }
    }

    public override void Dispose()
    {
        _stopping.Dispose();
        if (_ownedNats is { } owned)
        {
            _ = DisposeRelayAsync(owned);
        }

        base.Dispose();
    }

    internal void Tick()
    {
        var now = _time.GetTimestamp();
        var retention = (long)(_config.IdleChannelRetention.TotalSeconds * _time.TimestampFrequency);
        List<(ChannelConnection[] Targets, OutboundFrame Frame)> pushes = [];
        List<(string Subject, ChannelRelayMessage Message)> states = [];
        List<(ChannelTopic Topic, int Generation)> restarts = [];
        lock (_lock)
        {
            List<string>? removed = null;
            foreach (var (key, topic) in _topics)
            {
                if (ExpireRemote(topic, now) && topic.Subscribers.Length > 0)
                {
                    pushes.Add((topic.Subscribers, PresenceFrame(topic)));
                }

                if (topic.Local.Count > 0 && _nats is not null)
                {
                    states.Add((topic.Subject, StateMessage(topic)));
                }

                if (topic.Subscribers.Length > 0 && BeginRelay(topic) is var generation and >= 0)
                {
                    restarts.Add((topic, generation));
                }

                if (topic.Subscribers.Length == 0 && topic.Local.Count == 0 && now - topic.IdleSince > retention)
                {
                    (removed ??= []).Add(key);
                }
            }

            if (removed is not null)
            {
                foreach (var key in removed)
                {
                    RemoveTopic(key);
                }
            }
        }

        foreach (var (targets, frame) in pushes)
        {
            Fanout(targets, in frame, null);
        }

        foreach (var (subject, message) in states)
        {
            Publish(subject, message);
        }

        foreach (var (topic, generation) in restarts)
        {
            _ = RunRelayAsync(topic, generation);
        }
    }

    private bool TryGetOrCreate(ChannelScope scope, string name, out ChannelTopic topic, out ChannelRefused? refused)
    {
        var key = TopicKey(scope, name);
        if (_topics.TryGetValue(key, out var existing))
        {
            topic = existing;
            refused = null;
            return true;
        }

        var count = _scopeCounts.GetValueOrDefault(scope.Key);
        if (count >= _config.MaxChannelsPerDatabase || _topics.Count >= _config.MaxChannels)
        {
            topic = null!;
            refused = new ChannelRefused("channel_limit", $"This database already has {_config.MaxChannelsPerDatabase} active channels on this node.");
            return false;
        }

        topic = new ChannelTopic(scope, name, scope.Subject(_config.SubjectPrefix, name)) { IdleSince = _time.GetTimestamp() };
        _topics[key] = topic;
        _scopeCounts[scope.Key] = count + 1;
        refused = null;
        return true;
    }

    private void RemoveTopic(string key)
    {
        if (!_topics.Remove(key, out var topic))
        {
            return;
        }

        topic.Removed = true;
        topic.RelayGeneration++;
        var count = _scopeCounts.GetValueOrDefault(topic.Scope.Key);
        if (count <= 1)
        {
            _scopeCounts.Remove(topic.Scope.Key);
        }
        else
        {
            _scopeCounts[topic.Scope.Key] = count - 1;
        }
    }

    private static bool ExpireRemote(ChannelTopic topic, long now)
    {
        if (topic.Remote.Count == 0)
        {
            return false;
        }

        List<string>? expired = null;
        foreach (var (id, member) in topic.Remote)
        {
            if (member.ExpiresAt <= now)
            {
                (expired ??= []).Add(id);
            }
        }

        if (expired is null)
        {
            return false;
        }

        foreach (var id in expired)
        {
            topic.Remote.Remove(id);
        }

        return true;
    }

    private static int MemberCount(ChannelTopic topic) => topic.Local.Count + topic.Remote.Count;

    private static OutboundFrame PresenceFrame(ChannelTopic topic)
    {
        var members = new List<ChannelPresenceMember>(MemberCount(topic));
        foreach (var (id, data) in topic.Local)
        {
            members.Add(new ChannelPresenceMember(id, data));
        }

        foreach (var (id, member) in topic.Remote)
        {
            if (!topic.Local.ContainsKey(id))
            {
                members.Add(new ChannelPresenceMember(id, member.Data));
            }
        }

        members.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        var presence = JsonSerializer.SerializeToElement(members, ServerJson.Options);
        return OutboundFrame.CreatePreFramed(Serialize(new ChannelServerFrame(ChannelOps.Presence, topic.Name, Data: presence)));
    }

    private ChannelRelayMessage StateMessage(ChannelTopic topic)
    {
        var members = new List<ChannelPresenceMember>(topic.Local.Count);
        foreach (var (id, data) in topic.Local)
        {
            members.Add(new ChannelPresenceMember(id, data));
        }

        return new ChannelRelayMessage(NodeId, ChannelRelayKinds.State, Members: members, TtlSeconds: TtlSeconds);
    }

    private int TtlSeconds => (int)Math.Ceiling(_config.PresenceTtl.TotalSeconds);

    private static bool Fanout(ChannelConnection[] targets, in OutboundFrame frame, ChannelConnection? except)
    {
        var hitHighWater = false;
        for (var i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (!ReferenceEquals(target, except) && target.TryEnqueue(in frame, out var hw) && hw)
            {
                hitHighWater = true;
            }
        }

        return hitHighWater;
    }

    private static bool FanoutDeferred(ChannelConnection[] targets, in OutboundFrame frame, ChannelConnection? except, List<ChannelConnection> wakeList)
    {
        var hitHighWater = false;
        for (var i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (!ReferenceEquals(target, except) && target.TryEnqueueDeferred(in frame, wakeList, out var hw) && hw)
            {
                hitHighWater = true;
            }
        }

        return hitHighWater;
    }

    private static string TopicKey(ChannelScope scope, string name) => string.Concat(scope.Key, TopicSeparator, name);

    [LoggerMessage(EventId = 9304, Level = LogLevel.Warning, Message = "Realtime delivery since last check. Closed {SlowConsumers} slow subscribers and dropped {RelayDrops} relay messages")]
    private static partial void LogDeliveryPressure(ILogger logger, long slowConsumers, long relayDrops);

    [LoggerMessage(EventId = 9301, Level = LogLevel.Warning, Message = "Channel maintenance tick failed")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);
}
