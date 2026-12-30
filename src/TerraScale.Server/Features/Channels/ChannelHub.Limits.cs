using System.Net.WebSockets;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelConnectionHandle(
    string ProjectId,
    string? CallerKey,
    ChannelPlanLimits Limits);

public readonly record struct ChannelAdmissionRefused(string Code, string Message, TimeSpan RetryAfter);

public readonly union ChannelAcquireOutcome(ChannelConnectionHandle, ChannelAdmissionRefused);

internal sealed class ChannelProjectState(ChannelPlanLimits limits, long nowTicks, ChannelsConfig config)
{
    public ChannelPlanLimits Limits { get; set; } = limits;
    public int Connections { get; set; }
    public int Channels { get; set; }
    public long PresenceBytes { get; set; }
    public long MessagesIn { get; set; }
    public long MessagesOut { get; set; }
    public long BytesIn { get; set; }
    public long BytesOut { get; set; }
    public long Errors { get; set; }
    public long LastActiveTick { get; set; }
    public ChannelRateBucket Inbound { get; } = new(Math.Max(limits.MaxInboundPerSecond * 2, config.InboundBurst), nowTicks);
    public ChannelRateBucket Outbound { get; } = new(Math.Max(limits.MaxOutboundPerSecond * 2, config.OutboundBurst), nowTicks);
    public ChannelRateBucket FairInbound { get; } = new(Math.Max(limits.MaxInboundPerSecond, config.InboundBurst), nowTicks);
    public ChannelRateBucket FairOutbound { get; } = new(Math.Max(limits.MaxOutboundPerSecond, config.OutboundBurst), nowTicks);
}

internal sealed class ChannelCallerState(int burst, long nowTicks)
{
    public int Connections { get; set; }
    public ChannelRateBucket Inbound { get; } = new(burst, nowTicks);
}

public sealed record ChannelsSaturation(
    int Connections,
    int MaxConnections,
    int ActiveChannels,
    int MaxChannels,
    long PresenceMembers,
    long PresenceBytes,
    long MaxPresenceBytes,
    long QueuedBytes,
    long MaxQueuedBytes,
    long SlowConsumers,
    long RelayDropped,
    long RateLimited,
    long QuotaRejected,
    long CapacityRejected,
    long OriginRejected,
    long ProtocolErrors,
    long MessagesIn,
    long MessagesOut,
    long BytesIn,
    long BytesOut,
    long Errors,
    bool RelayEnabled,
    bool RelayConnected,
    bool Stopping,
    int ServerInboundRate = 0,
    int ServerOutboundRate = 0,
    int ActiveProjects = 0,
    int LatencyGuardLevel = 0,
    bool MemoryUnderPressure = false);

public sealed partial class ChannelHub
{
    private readonly Dictionary<string, ChannelProjectState> _projects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChannelCallerState> _callers = new(StringComparer.Ordinal);
    private readonly HashSet<ChannelConnection> _activeConnections = [];
    private readonly Lock _relayOrderLock = new();
    private readonly ChannelTicketStore _tickets = new();
    private readonly ChannelRateBucket _serverInbound;
    private readonly ChannelRateBucket _serverOutbound;
    private bool _relayDraining;
    private long _queuedBytes;
    private long _totalPresenceBytes;
    private long _totalPresenceMembers;
    private long _activeProjectRefreshTick;
    private int _activeProjectCount = 1;
    private long _channelActivityTick;
    private int _cachedLatencyLevel;

    public ChannelTicketResponse? IssueTicket(ChannelScope scope, string ownerId, string credential) =>
        _tickets.Issue(scope, ownerId, credential, _time.GetUtcNow());

    public bool TryConsumeTicket(string rawTicket, out ChannelTicket? ticket) =>
        _tickets.TryConsume(rawTicket, _time.GetUtcNow(), out ticket);

    public long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    public long TotalPresenceBytes => Interlocked.Read(ref _totalPresenceBytes);

    public ChannelUsageMeter UsageMeter { get; }

    public bool RelayConnected => _relayNats is NATS.Client.Core.NatsConnection { ConnectionState: NATS.Client.Core.NatsConnectionState.Open };

    internal ChannelAcquireOutcome TryAcquire(string projectId, string? callerKey, string? planSlug)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var limits = ChannelPlanLimits.ForPlan(planSlug, _config);
        var now = _time.GetTimestamp();
        lock (_lock)
        {
            if (_stopping.IsCancellationRequested)
            {
                UsageMeter.RecordError(null, ChannelCloseCodes.ServerShuttingDown);
                return new ChannelAdmissionRefused(ChannelCloseCodes.ServerShuttingDown, "The server is shutting down.", TimeSpan.FromSeconds(5));
            }

            if (_memoryGuard is { IsUnderChannelPressure: true })
            {
                UsageMeter.RecordError(null, "capacity_exceeded");
                return new ChannelAdmissionRefused("server_memory_low", "This server is short of memory and is not accepting new channel connections right now.", TimeSpan.FromSeconds(5));
            }

            if (_connections >= _config.MaxConnections)
            {
                UsageMeter.RecordError(null, "capacity_exceeded");
                return new ChannelAdmissionRefused("channel_capacity_exceeded", $"The channel connection limit of {_config.MaxConnections} on this node is exhausted.", TimeSpan.FromSeconds(5));
            }

            var project = GetOrCreateProjectLocked(projectId, limits, now);
            project.Limits = limits;
            if (project.Connections >= limits.MaxConnections)
            {
                project.Errors++;
                UsageMeter.RecordError(new ChannelScope(projectId, string.Empty), "capacity_exceeded");
                return new ChannelAdmissionRefused("channel_capacity_exceeded", $"The channel connection limit of {limits.MaxConnections} for this project's {limits.PlanSlug} plan is exhausted.", TimeSpan.FromSeconds(5));
            }

            ChannelCallerState? caller = null;
            if (callerKey is { Length: > 0 })
            {
                if (!_callers.TryGetValue(callerKey, out caller))
                {
                    caller = new ChannelCallerState(_config.CallerInboundBurst, now);
                    _callers[callerKey] = caller;
                }

                if (caller.Connections >= _config.MaxConnectionsPerCaller)
                {
                    project.Errors++;
                    UsageMeter.RecordError(new ChannelScope(projectId, string.Empty), "capacity_exceeded");
                    return new ChannelAdmissionRefused("channel_capacity_exceeded", $"The channel connection limit of {_config.MaxConnectionsPerCaller} per API key or user is exhausted.", TimeSpan.FromSeconds(5));
                }

                caller.Connections++;
            }

            project.Connections++;
            _connections++;
            return new ChannelConnectionHandle(projectId, callerKey, limits);
        }
    }

    internal void RegisterConnection(ChannelConnection connection)
    {
        lock (_lock)
        {
            _activeConnections.Add(connection);
        }
    }

    internal void UnregisterConnection(ChannelConnection connection)
    {
        lock (_lock)
        {
            _activeConnections.Remove(connection);
        }
    }

    internal void Release(ChannelConnectionHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_lock)
        {
            _connections = Math.Max(0, _connections - 1);
            if (_projects.TryGetValue(handle.ProjectId, out var project))
            {
                project.Connections = Math.Max(0, project.Connections - 1);
                MaybePruneProjectLocked(handle.ProjectId, project);
            }

            if (handle.CallerKey is { Length: > 0 } key && _callers.TryGetValue(key, out var caller))
            {
                caller.Connections = Math.Max(0, caller.Connections - 1);
                if (caller.Connections == 0)
                {
                    _callers.Remove(key);
                }
            }
        }
    }

    internal bool TryTakeCallerInbound(string? callerKey)
    {
        if (callerKey is not { Length: > 0 })
        {
            return true;
        }

        ChannelCallerState? caller;
        lock (_lock)
        {
            if (!_callers.TryGetValue(callerKey, out caller))
            {
                return true;
            }
        }

        var rate = (double)_config.CallerInboundMessagesPerSecond / _time.TimestampFrequency;
        return caller.Inbound.TryTake(_time.GetTimestamp(), rate, _config.CallerInboundBurst);
    }

    internal bool TryTakeProjectInbound(string projectId)
    {
        ChannelProjectState? project;
        var now = _time.GetTimestamp();
        int active;
        lock (_lock)
        {
            if (!_projects.TryGetValue(projectId, out project))
            {
                return true;
            }

            project.LastActiveTick = now;
            active = RefreshActiveProjectsLocked(now);
        }

        Interlocked.Exchange(ref _channelActivityTick, now);
        var planRate = (double)project.Limits.MaxInboundPerSecond / _time.TimestampFrequency;
        var planBurst = Math.Max(project.Limits.MaxInboundPerSecond * 2, _config.InboundBurst);
        if (!project.Inbound.TryTake(now, planRate, planBurst))
        {
            return false;
        }

        var factor = LatencyThrottleFactor();
        var serverRate = Math.Max(10.0, _config.ServerInboundMessagesPerSecond * factor);
        if (active > 1)
        {
            var fairRate = Math.Max(10.0, serverRate / active);
            var fairBurst = Math.Max(fairRate, _config.InboundBurst);
            if (!project.FairInbound.TryTake(now, fairRate / _time.TimestampFrequency, fairBurst))
            {
                return false;
            }
        }

        return _serverInbound.TryTake(now, serverRate / _time.TimestampFrequency, Math.Max(serverRate * 2, _config.InboundBurst));
    }

    internal bool TryTakeProjectOutbound(string projectId, int count)
    {
        if (count <= 0)
        {
            return true;
        }

        ChannelProjectState? project;
        var now = _time.GetTimestamp();
        int active;
        lock (_lock)
        {
            if (!_projects.TryGetValue(projectId, out project))
            {
                return true;
            }

            project.LastActiveTick = now;
            active = RefreshActiveProjectsLocked(now);
        }

        Interlocked.Exchange(ref _channelActivityTick, now);
        var planRate = (double)project.Limits.MaxOutboundPerSecond / _time.TimestampFrequency;
        var planBurst = Math.Max(project.Limits.MaxOutboundPerSecond * 2, _config.OutboundBurst);
        if (!project.Outbound.TryTake(now, planRate, planBurst, count))
        {
            return false;
        }

        var factor = LatencyThrottleFactor();
        var serverRate = Math.Max(50.0, _config.ServerOutboundMessagesPerSecond * factor);
        if (active > 1)
        {
            var fairRate = Math.Max(50.0, serverRate / active);
            var fairBurst = Math.Max(fairRate, Math.Max(_config.OutboundBurst, count));
            if (!project.FairOutbound.TryTake(now, fairRate / _time.TimestampFrequency, fairBurst, count))
            {
                return false;
            }
        }

        return _serverOutbound.TryTake(now, serverRate / _time.TimestampFrequency, Math.Max(serverRate * 2, Math.Max(_config.OutboundBurst, count)), count);
    }

    private int RefreshActiveProjectsLocked(long now)
    {
        var window = _time.TimestampFrequency;
        if (now - _activeProjectRefreshTick < window / 4)
        {
            return _activeProjectCount;
        }

        _activeProjectRefreshTick = now;
        var cutoff = now - (window * 2);
        var count = 0;
        foreach (var state in _projects.Values)
        {
            if (state.LastActiveTick >= cutoff)
            {
                count++;
            }
        }

        _activeProjectCount = Math.Max(1, count);
        return _activeProjectCount;
    }

    private double LatencyThrottleFactor() => Volatile.Read(ref _cachedLatencyLevel) switch
    {
        (int)TerraScale.Functions.Capacity.GuardLevel.Halved => 0.5,
        (int)TerraScale.Functions.Capacity.GuardLevel.Stopped => 0.2,
        _ => 1.0,
    };

    private void EvaluateLatencyGuard()
    {
        if (_dbLatency.TakeWindow(_latencyGuard.WindowLength) is { } window)
        {
            var quiet = _time.GetTimestamp() - Interlocked.Read(ref _channelActivityTick) > _time.TimestampFrequency * 5;
            _ = _latencyGuard.OnWindow(window, quiet, TerraScale.Functions.Capacity.GuardMargin.Default);
            Volatile.Write(ref _cachedLatencyLevel, (int)_latencyGuard.Level);
        }
    }

    internal bool TryReserveQueuedBytes(int bytes)
    {
        if (bytes <= 0)
        {
            return true;
        }

        var updated = Interlocked.Add(ref _queuedBytes, bytes);
        if (updated <= _config.MaxQueuedBytes)
        {
            return true;
        }

        Interlocked.Add(ref _queuedBytes, -bytes);
        return false;
    }

    internal void ReleaseQueuedBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        var updated = Interlocked.Add(ref _queuedBytes, -bytes);
        if (updated < 0)
        {
            Interlocked.Exchange(ref _queuedBytes, 0);
        }
    }

    internal void RecordProjectTraffic(ChannelScope scope, long msgIn, long msgOut, long bytesIn, long bytesOut, long errors = 0)
    {
        if (msgIn > 0 || bytesIn > 0)
        {
            UsageMeter.RecordInbound(scope, 0, msgIn, bytesIn);
        }

        if (msgOut > 0 || bytesOut > 0)
        {
            UsageMeter.RecordOutbound(scope, msgOut, bytesOut);
        }

        lock (_lock)
        {
            if (_projects.TryGetValue(scope.ProjectId, out var project))
            {
                project.MessagesIn += msgIn;
                project.MessagesOut += msgOut;
                project.BytesIn += bytesIn;
                project.BytesOut += bytesOut;
                project.Errors += errors;
            }
        }
    }

    internal void RecordProjectInboundOp(ChannelScope scope, long bytesIn)
    {
        UsageMeter.RecordInbound(scope, 1, 1, bytesIn);
        lock (_lock)
        {
            if (_projects.TryGetValue(scope.ProjectId, out var project))
            {
                project.MessagesIn++;
                project.BytesIn += bytesIn;
            }
        }
    }

    internal void RecordProjectError(ChannelScope? scope, string kind)
    {
        UsageMeter.RecordError(scope, kind);
        if (scope is null)
        {
            return;
        }

        lock (_lock)
        {
            if (_projects.TryGetValue(scope.ProjectId, out var project))
            {
                project.Errors++;
            }
        }
    }

    public ChannelsProjectResponse ListProject(string projectId, string? databaseFilter = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var entries = new List<ProjectChannelEntry>();
        var connections = 0;
        long totalPresence = 0;
        long totalPresenceBytes = 0;
        long msgIn = 0;
        long msgOut = 0;
        long bytesIn = 0;
        long bytesOut = 0;
        long errors = 0;
        ChannelPlanLimits limits = ChannelPlanLimits.ForPlan("free", _config);
        lock (_lock)
        {
            if (_projects.TryGetValue(projectId, out var project))
            {
                connections = project.Connections;
                msgIn = project.MessagesIn;
                msgOut = project.MessagesOut;
                bytesIn = project.BytesIn;
                bytesOut = project.BytesOut;
                errors = project.Errors;
                limits = project.Limits;
            }

            foreach (var topic in _topics.Values)
            {
                if (!string.Equals(topic.Scope.ProjectId, projectId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (databaseFilter is { Length: > 0 } db && !string.Equals(topic.Scope.DatabaseId, db, StringComparison.Ordinal))
                {
                    continue;
                }

                var present = MemberCount(topic);
                totalPresence += present;
                totalPresenceBytes += topic.PresenceBytes;
                entries.Add(new ProjectChannelEntry(
                    topic.Scope.DatabaseId,
                    topic.Name,
                    topic.Subscribers.Length,
                    present,
                    topic.Published,
                    topic.PresenceBytes));
            }
        }

        entries.Sort(static (a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Database, b.Database);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Name, b.Name);
        });

        return new ChannelsProjectResponse(
            projectId,
            connections,
            entries.Count,
            totalPresence,
            totalPresenceBytes,
            msgIn,
            msgOut,
            bytesIn,
            bytesOut,
            errors,
            limits.PlanSlug,
            limits.MaxConnections,
            limits.MaxChannels,
            limits.MaxInboundPerSecond,
            limits.MaxOutboundPerSecond,
            RelayEnabled,
            RelayConnected,
            entries);
    }

    public ChannelsSaturation GetSaturation()
    {
        int activeChannels;
        long presenceMembers;
        long presenceBytes;
        lock (_lock)
        {
            activeChannels = _topics.Count;
            presenceMembers = _totalPresenceMembers;
            presenceBytes = _totalPresenceBytes;
        }

        var traffic = UsageMeter.Snapshot();
        return new ChannelsSaturation(
            Connections,
            _config.MaxConnections,
            activeChannels,
            _config.MaxChannels,
            presenceMembers,
            presenceBytes,
            _config.MaxTotalPresenceBytes,
            QueuedBytes,
            _config.MaxQueuedBytes,
            traffic.SlowConsumers,
            RelayDropped,
            traffic.RateLimited,
            traffic.QuotaRejected,
            UsageMeter.CapacityRejected,
            UsageMeter.OriginRejected,
            UsageMeter.ProtocolErrors,
            traffic.MessagesIn,
            traffic.MessagesOut,
            traffic.BytesIn,
            traffic.BytesOut,
            traffic.Errors,
            RelayEnabled,
            RelayConnected,
            _stopping.IsCancellationRequested,
            _config.ServerInboundMessagesPerSecond,
            _config.ServerOutboundMessagesPerSecond,
            Volatile.Read(ref _activeProjectCount),
            Volatile.Read(ref _cachedLatencyLevel),
            _memoryGuard?.IsUnderChannelPressure ?? false);
    }

    private Task StartDrain()
    {
        lock (_lock)
        {
            return _drainTask ??= DrainConnectionsAsync();
        }
    }

    private async Task DrainConnectionsAsync()
    {
        ChannelConnection[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _activeConnections];
        }

        if (snapshot.Length == 0)
        {
            return;
        }

        const int waves = 8;
        var waveSize = Math.Max(1, (snapshot.Length + waves - 1) / waves);
        var windowMs = Math.Max(0, (int)_config.ShutdownDrainWindow.TotalMilliseconds);
        var stepDelay = waves > 1 && windowMs > 0 ? TimeSpan.FromMilliseconds(windowMs / waves) : TimeSpan.Zero;
        for (var i = 0; i < snapshot.Length; i++)
        {
            var retryMs = 1_500 + Random.Shared.Next(0, 7_000);
            var conn = snapshot[i];
            conn.BeginGracefulShutdown(retryMs);
            if (stepDelay > TimeSpan.Zero && (i + 1) % waveSize == 0 && i + 1 < snapshot.Length)
            {
                await Task.Delay(stepDelay).ConfigureAwait(false);
            }
        }
    }

    private ChannelProjectState GetOrCreateProjectLocked(string projectId, ChannelPlanLimits limits, long nowTicks)
    {
        if (!_projects.TryGetValue(projectId, out var project))
        {
            project = new ChannelProjectState(limits, nowTicks, _config);
            _projects[projectId] = project;
        }

        return project;
    }

    private void MaybePruneProjectLocked(string projectId, ChannelProjectState project)
    {
        if (project.Connections == 0 && project.Channels == 0 && project.PresenceBytes == 0 && project.MessagesIn == 0 && project.MessagesOut == 0 && project.Errors == 0)
        {
            _projects.Remove(projectId);
        }
    }

    private void AdjustPresenceTotalsLocked(ChannelTopic topic, int memberDelta, long byteDelta)
    {
        topic.PresenceBytes = Math.Max(0, topic.PresenceBytes + byteDelta);
        _totalPresenceBytes = Math.Max(0, _totalPresenceBytes + byteDelta);
        _totalPresenceMembers = Math.Max(0, _totalPresenceMembers + memberDelta);
        if (_projects.TryGetValue(topic.Scope.ProjectId, out var project))
        {
            project.PresenceBytes = Math.Max(0, project.PresenceBytes + byteDelta);
        }
    }

    private static int EstimatePresenceBytes(string id, System.Text.Json.JsonElement data) =>
        id.Length + (data.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null ? 4 : System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(data).Length) + 24;

    private static bool Fanout(ChannelConnection[] targets, in OutboundFrame frame, ChannelConnection? except, ChannelHub? hub = null)
    {
        var hitHighWater = false;
        long delivered = 0;
        long bytes = 0;
        var frameBytes = frame.Length;
        ChannelScope? scope = null;
        for (var i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (!ReferenceEquals(target, except))
            {
                if (target.TryEnqueue(in frame, out var hw))
                {
                    delivered++;
                    bytes += frameBytes;
                    scope ??= target.Scope;
                    if (hw)
                    {
                        hitHighWater = true;
                    }
                }
            }
        }

        if (hub is not null && delivered > 0 && scope is not null)
        {
            hub.RecordProjectTraffic(scope, 0, delivered, 0, bytes);
        }

        return hitHighWater;
    }

    private static bool FanoutDeferred(ChannelConnection[] targets, in OutboundFrame frame, ChannelConnection? except, List<ChannelConnection> wakeList, ChannelHub? hub = null)
    {
        var hitHighWater = false;
        long delivered = 0;
        long bytes = 0;
        var frameBytes = frame.Length;
        ChannelScope? scope = null;
        for (var i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (!ReferenceEquals(target, except))
            {
                if (target.TryEnqueueDeferred(in frame, wakeList, out var hw))
                {
                    delivered++;
                    bytes += frameBytes;
                    scope ??= target.Scope;
                    if (hw)
                    {
                        hitHighWater = true;
                    }
                }
            }
        }

        if (hub is not null && delivered > 0 && scope is not null)
        {
            hub.RecordProjectTraffic(scope, 0, delivered, 0, bytes);
        }

        return hitHighWater;
    }
}
