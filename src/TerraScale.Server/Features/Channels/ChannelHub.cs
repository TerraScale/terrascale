using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NATS.Client.Core;
using TerraScale.Server.Features.Analytics;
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

    public long PresenceBytes { get; set; }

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
    private readonly TerraScale.Server.Features.Memory.DatabaseMemoryGuard? _memoryGuard;
    private readonly TerraScale.Engine.DocumentEngine? _engine;
    private readonly TerraScale.Functions.Capacity.DatabaseLatency _dbLatency;
    private readonly TerraScale.Functions.Capacity.LatencyGuard _latencyGuard;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ChannelTopic> _topics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _scopeCounts = new(StringComparer.Ordinal);
    private readonly Channel<RelayOutbound> _relay;
    private readonly CancellationTokenSource _stopping = new();
    private readonly byte[] _nodeIdUtf8;
    private readonly byte[] _relaySelfPrefix;
    private readonly byte[] _relayBroadcastPrefix;
    private readonly long _burstWindowTicks;
    private readonly CancellationTokenRegistration _lifetimeRegistration;
    private Task? _drainTask;
    private int _connections;
    private int _relayPending;
    private long _relayDropped;
    private long _reportedDrops;
    private long _slowConsumers;

    public ChannelHub(
        ChannelsConfig config,
        TimeProvider time,
        ILogger<ChannelHub> logger,
        INatsConnection? nats = null,
        MetricsAggregator? metrics = null,
        IHostApplicationLifetime? lifetime = null,
        TerraScale.Server.Features.Memory.DatabaseMemoryGuard? memoryGuard = null,
        TerraScale.Engine.DocumentEngine? engine = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _config = config;
        _time = time;
        _logger = logger;
        _nats = nats;
        _memoryGuard = memoryGuard;
        _engine = engine;
        _dbLatency = new TerraScale.Functions.Capacity.DatabaseLatency(time);
        _latencyGuard = new TerraScale.Functions.Capacity.LatencyGuard(time)
        {
            WindowLength = TimeSpan.FromSeconds(10),
            RestoreInterval = TimeSpan.FromSeconds(30),
        };
        var initNow = time.GetTimestamp();
        _serverInbound = new ChannelRateBucket(config.ServerInboundBurst, initNow);
        _serverOutbound = new ChannelRateBucket(config.ServerOutboundBurst, initNow);
        UsageMeter = new ChannelUsageMeter(time, metrics);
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
        if (lifetime is not null)
        {
            _lifetimeRegistration = lifetime.ApplicationStopping.Register(
                static state => ((ChannelHub)state!).StartDrain(),
                this);
        }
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
                    stats.Add(new ChannelStats(topic.Name, topic.Subscribers.Length, MemberCount(topic), topic.Published)
                    {
                        PresenceBytes = topic.PresenceBytes,
                    });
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
            if (topic.Local.Remove(connection.Id, out var removedData))
            {
                AdjustPresenceTotalsLocked(topic, -1, -EstimatePresenceBytes(connection.Id, removedData));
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
            Fanout(targets, in frame, null, this);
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
        ChannelHub hub,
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
            var expected = ReferenceEquals(sender, null) ? targets.Length : targets.Length - 1;
            if (expected > 0 && !hub.TryTakeProjectOutbound(topic.Scope.ProjectId, expected))
            {
                hub.RecordProjectError(topic.Scope, ChannelCloseCodes.RateLimited);
                return false;
            }

            var frame = ChannelFrameCodec.WriteBroadcastFrame(ref slab, ref slabOffset, topic.BroadcastPrefix, parsed.EventUtf8, parsed.EventSafeAscii, parsed.EventString, parsed.DataUtf8, parsed.HasData);
            hitHighWater = wakeList is not null
                ? FanoutDeferred(targets, in frame, sender, wakeList, hub)
                : Fanout(targets, in frame, sender, hub);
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
            if (_topics.TryGetValue(TopicKey(scope, name), out var topic))
            {
                topic.IncrementPublished();
                targets = topic.Subscribers;
                prefix = topic.BroadcastPrefix;
                subject = topic.Subject;
            }
        }

        if (targets.Length > 0 && prefix is not null)
        {
            if (!TryTakeProjectOutbound(scope.ProjectId, targets.Length))
            {
                RecordProjectError(scope, ChannelCloseCodes.RateLimited);
                return false;
            }

            byte[]? slab = null;
            var offset = 0;
            var frame = ChannelFrameCodec.WriteBroadcastFrame(ref slab, ref offset, prefix, default, false, eventName, rawData, hasData, useSlab: false);
            Fanout(targets, in frame, sender, this);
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
        var addedBytes = EstimatePresenceBytes(connection.Id, data);
        lock (_lock)
        {
            if (!_topics.TryGetValue(TopicKey(connection.Scope, name), out var topic) || Array.IndexOf(topic.Subscribers, connection) < 0)
            {
                return new ChannelRefused("not_subscribed", $"Subscribe to '{name}' before tracking presence.");
            }

            var isLocal = topic.Local.TryGetValue(connection.Id, out var existingLocal);
            RemoteMember existingRemote = default;
            var isRemote = !isLocal && topic.Remote.TryGetValue(connection.Id, out existingRemote);
            var existingBytes = isLocal
                ? EstimatePresenceBytes(connection.Id, existingLocal)
                : isRemote
                    ? EstimatePresenceBytes(connection.Id, existingRemote.Data)
                    : 0;
            var deltaBytes = addedBytes - existingBytes;
            var memberDelta = (isLocal || isRemote) ? 0 : 1;

            var maxPresence = _projects.TryGetValue(connection.Scope.ProjectId, out var project)
                ? project.Limits.MaxPresencePerChannel
                : _config.MaxPresencePerChannel;
            var maxProjectBytes = project?.Limits.MaxPresenceBytes ?? _config.MaxPresenceBytesPerProject;

            if (memberDelta > 0 && MemberCount(topic) >= maxPresence)
            {
                RecordProjectError(connection.Scope, "presence_limit");
                return new ChannelRefused("presence_limit", $"Channel '{name}' already tracks {maxPresence} members.");
            }

            if (topic.PresenceBytes + deltaBytes > _config.MaxPresenceBytesPerChannel)
            {
                RecordProjectError(connection.Scope, "presence_too_large");
                return new ChannelRefused("presence_too_large", $"Channel '{name}' presence state is limited to {_config.MaxPresenceBytesPerChannel} bytes.");
            }

            if ((project?.PresenceBytes ?? 0) + deltaBytes > maxProjectBytes)
            {
                RecordProjectError(connection.Scope, "presence_limit");
                return new ChannelRefused("presence_limit", $"Project presence memory is limited to {maxProjectBytes} bytes.");
            }

            if (_totalPresenceBytes + deltaBytes > _config.MaxTotalPresenceBytes)
            {
                RecordProjectError(connection.Scope, "presence_limit");
                return new ChannelRefused("presence_limit", "Server presence capacity is exhausted.");
            }

            if (isRemote)
            {
                topic.Remote.Remove(connection.Id);
            }

            topic.Local[connection.Id] = data;
            AdjustPresenceTotalsLocked(topic, memberDelta, deltaBytes);
            presence = PresenceFrame(topic);
            targets = topic.Subscribers;
            subject = topic.Subject;
        }

        Fanout(targets, in presence, null, this);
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
            if (!_topics.TryGetValue(TopicKey(connection.Scope, name), out var topic) || !topic.Local.Remove(connection.Id, out var removed))
            {
                return;
            }

            AdjustPresenceTotalsLocked(topic, -1, -EstimatePresenceBytes(connection.Id, removed));
            presence = PresenceFrame(topic);
            targets = topic.Subscribers;
            subject = topic.Subject;
        }

        Fanout(targets, in presence, null, this);
        Publish(subject, new ChannelRelayMessage(NodeId, ChannelRelayKinds.Untrack, Id: connection.Id));
    }

    internal static byte[] Serialize(ChannelServerFrame frame) =>
        JsonSerializer.SerializeToUtf8Bytes(frame, ServerJson.Options);

    internal static byte[] ErrorFrame(string channel, string code, string message, int? retryAfterMs = null) =>
        Serialize(new ChannelServerFrame(ChannelOps.Error, channel, Code: code, Message: message, RetryAfterMs: retryAfterMs));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Action<TerraScale.Engine.EngineOperation, long>? chainedObserver = null;
        Action<TerraScale.Engine.EngineOperation, long>? previousObserver = null;
        if (_engine is not null)
        {
            var msPerTick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            previousObserver = _engine.OperationObserver;
            chainedObserver = (op, ticks) =>
            {
                _dbLatency.Record(
                    op == TerraScale.Engine.EngineOperation.Read
                        ? TerraScale.Functions.Capacity.DatabaseOperation.Read
                        : TerraScale.Functions.Capacity.DatabaseOperation.Write,
                    ticks * msPerTick);
                previousObserver?.Invoke(op, ticks);
            };
            _engine.OperationObserver = chainedObserver;
        }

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
                    EvaluateLatencyGuard();
                    ReportDeliveryPressure();
                    UsageMeter.Flush();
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

        if (_engine is not null && ReferenceEquals(_engine.OperationObserver, chainedObserver))
        {
            _engine.OperationObserver = previousObserver;
        }

        _relay.Writer.TryComplete();
        await pump.ConfigureAwait(false);
        UsageMeter.Flush();
        ReportDeliveryPressure();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _lifetimeRegistration.Dispose();
        await StartDrain().ConfigureAwait(false);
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
            Fanout(targets, in frame, null, this);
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
        var project = _projects.TryGetValue(scope.ProjectId, out var state) ? state : null;
        var maxProjectChannels = project?.Limits.MaxChannels ?? _config.MaxChannelsPerProject;
        if (count >= _config.MaxChannelsPerDatabase)
        {
            RecordProjectError(scope, "channel_limit");
            topic = null!;
            refused = new ChannelRefused("channel_limit", $"This database already has {_config.MaxChannelsPerDatabase} active channels on this node.");
            return false;
        }

        if (project is not null && project.Channels >= maxProjectChannels)
        {
            RecordProjectError(scope, "channel_limit");
            topic = null!;
            refused = new ChannelRefused("channel_limit", $"This project already has {maxProjectChannels} active channels on this node.");
            return false;
        }

        if (_topics.Count >= _config.MaxChannels)
        {
            RecordProjectError(scope, "channel_limit");
            topic = null!;
            refused = new ChannelRefused("channel_limit", "The channel limit on this node is exhausted.");
            return false;
        }

        topic = new ChannelTopic(scope, name, scope.Subject(_config.SubjectPrefix, name)) { IdleSince = _time.GetTimestamp() };
        _topics[key] = topic;
        _scopeCounts[scope.Key] = count + 1;
        if (project is not null)
        {
            project.Channels++;
        }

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
        if (topic.PresenceBytes > 0 || topic.Local.Count > 0 || topic.Remote.Count > 0)
        {
            AdjustPresenceTotalsLocked(topic, -(topic.Local.Count + topic.Remote.Count), -topic.PresenceBytes);
        }

        var count = _scopeCounts.GetValueOrDefault(topic.Scope.Key);
        if (count <= 1)
        {
            _scopeCounts.Remove(topic.Scope.Key);
        }
        else
        {
            _scopeCounts[topic.Scope.Key] = count - 1;
        }

        if (_projects.TryGetValue(topic.Scope.ProjectId, out var project))
        {
            project.Channels = Math.Max(0, project.Channels - 1);
            MaybePruneProjectLocked(topic.Scope.ProjectId, project);
        }
    }

    private bool ExpireRemote(ChannelTopic topic, long now)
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

        long removedBytes = 0;
        foreach (var id in expired)
        {
            if (topic.Remote.Remove(id, out var member))
            {
                removedBytes += EstimatePresenceBytes(id, member.Data);
            }
        }

        AdjustPresenceTotalsLocked(topic, -expired.Count, -removedBytes);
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

    private static string TopicKey(ChannelScope scope, string name) => string.Concat(scope.Key, TopicSeparator, name);

    [LoggerMessage(EventId = 9304, Level = LogLevel.Warning, Message = "Realtime delivery since last check. Closed {SlowConsumers} slow subscribers and dropped {RelayDrops} relay messages")]
    private static partial void LogDeliveryPressure(ILogger logger, long slowConsumers, long relayDrops);

    [LoggerMessage(EventId = 9301, Level = LogLevel.Warning, Message = "Channel maintenance tick failed")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);
}
