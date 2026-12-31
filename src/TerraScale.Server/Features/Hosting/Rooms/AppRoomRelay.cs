using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed partial class AppRoomRelay : IHostedService, IDisposable
{
    private readonly AppRooms _rooms;
    private readonly PeerDiscovery _discovery;
    private readonly ReplicationConfig _replication;
    private readonly AppRoomKnownApps _knownApps;
    private readonly RoomOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AppRoomRelay> _logger;
    private readonly RoomMetrics _metrics;
    private readonly HttpClient _http;
    private readonly string _bootId = Guid.NewGuid().ToString("N");
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PeerSender> _senders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeerInterestState> _interests = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private long _sequence;
    private long _lastSyncAttempt;
    private Task? _monitorTask;
    private int _started;
    private int _disposed;

    public AppRoomRelay(
        AppRooms rooms,
        PeerDiscovery discovery,
        ReplicationConfig replication,
        AppRoomKnownApps knownApps,
        TimeProvider timeProvider,
        ILogger<AppRoomRelay> logger,
        RoomOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(knownApps);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _rooms = rooms;
        _discovery = discovery;
        _replication = replication;
        _knownApps = knownApps;
        _options = options ?? rooms.Options;
        _timeProvider = timeProvider;
        _logger = logger;
        _metrics = rooms.Metrics;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: _options.PeerConnectTimeout,
            maxConnectionsPerServer: 4);
        _rooms.AttachRelay(this);
        _rooms.WhenInterestChanges(OnLocalInterestChanged);
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        SyncPeers();
        _monitorTask = Task.Run(() => MonitorLoopAsync(_shutdown.Token));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _rooms.WhenInterestChanges(null);
        _rooms.AttachRelay(null);
        await _shutdown.CancelAsync().ConfigureAwait(false);

        if (_monitorTask is { } monitor)
        {
            await WaitQuietlyAsync(monitor, cancellationToken).ConfigureAwait(false);
        }

        PeerSender[] senders;
        lock (_gate)
        {
            senders = [.. _senders.Values];
            _senders.Clear();
            _interests.Clear();
        }

        for (var i = 0; i < senders.Length; i++)
        {
            await senders[i].StopAsync(cancellationToken).ConfigureAwait(false);
        }

        _http.Dispose();
        _shutdown.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _rooms.WhenInterestChanges(null);
        _rooms.AttachRelay(null);
        _shutdown.Cancel();

        PeerSender[] senders;
        lock (_gate)
        {
            senders = [.. _senders.Values];
            _senders.Clear();
            _interests.Clear();
        }

        for (var i = 0; i < senders.Length; i++)
        {
            senders[i].Dispose();
        }

        _http.Dispose();
        _shutdown.Dispose();
    }

    public void TriggerInterestSync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        SyncPeers();
        PeerSender[] senders;
        lock (_gate)
        {
            senders = [.. _senders.Values];
        }

        for (var i = 0; i < senders.Length; i++)
        {
            senders[i].RequestSnapshot();
        }
    }

    internal void EnqueuePublish(AppKey key, AppRoomMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        SyncPeers();
        var now = _timeProvider.GetTimestamp();
        List<PeerSender>? targets = null;
        lock (_gate)
        {
            foreach (var (node, state) in _interests)
            {
                if (string.Equals(node, _replication.NodeId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (state.HasActiveInterest(key, message.Room, now) && _senders.TryGetValue(node, out var sender))
                {
                    targets ??= [];
                    targets.Add(sender);
                }
            }
        }

        if (targets is null)
        {
            return;
        }

        var wire = new RoomRelayMessage(
            key.ProjectId,
            RoomWireValidation.WireName(key),
            message.Room,
            message.Name,
            message.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : message.Data,
            message.Body.IsEmpty ? null : message.Body.ToArray(),
            message.Binary,
            Hop: 1);

        for (var i = 0; i < targets.Count; i++)
        {
            targets[i].EnqueueMessage(wire);
        }
    }

    public async ValueTask<RoomRelayResponse> ReceiveBatchAsync(
        string? headerNode,
        RoomRelayRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new RoomRelayResponse("accepted", 0, 0, false);
        }

        var peerNode = !string.IsNullOrEmpty(headerNode) ? headerNode : request.OriginNode;
        if (string.Equals(request.OriginNode, _replication.NodeId, StringComparison.Ordinal)
            || string.Equals(peerNode, _replication.NodeId, StringComparison.Ordinal))
        {
            _metrics.RemoteIgnoredLoop();
            return new RoomRelayResponse("accepted", 0, 0, false);
        }

        var ignoredUnknownApp = 0;
        var interestApplied = false;
        var peerRestarted = false;
        if (request.Interest is { } interest)
        {
            _metrics.InterestUpdatesReceived();
            (interestApplied, ignoredUnknownApp, peerRestarted) = await ApplyInterestAsync(peerNode, interest, cancellationToken).ConfigureAwait(false);
        }

        if (peerRestarted)
        {
            PeerSender? sender;
            lock (_gate)
            {
                _senders.TryGetValue(peerNode, out sender);
            }

            sender?.RequestSnapshot();
        }

        var accepted = 0;
        if (request.Messages is { Count: > 0 } messages)
        {
            for (var i = 0; i < messages.Count; i++)
            {
                var wire = messages[i];
                if (wire is null)
                {
                    _metrics.RemoteRejectedInvalid();
                    continue;
                }

                if (wire.Hop != 1)
                {
                    _metrics.RemoteIgnoredLoop();
                    continue;
                }

                var key = RoomWireValidation.WireKey(wire.ProjectId, wire.App);
                if (!RoomValidation.IsValidAppKey(key))
                {
                    _metrics.RemoteRejectedInvalid();
                    continue;
                }

                if (!await _knownApps.IsKnownAsync(key, cancellationToken).ConfigureAwait(false))
                {
                    ignoredUnknownApp++;
                    _metrics.RemoteIgnoredUnknownApp();
                    continue;
                }

                _metrics.RemoteReceived();
                var body = wire.Body is { Length: > 0 } bytes ? bytes : ReadOnlyMemory<byte>.Empty;
                var data = wire.Data is { } element && element.ValueKind != JsonValueKind.Undefined ? element : default;
                var message = new AppRoomMessage(wire.Room, wire.Event, data, body, wire.Binary);
                _rooms.DeliverRemote(key, message);
                accepted++;
            }
        }

        return new RoomRelayResponse("accepted", accepted, ignoredUnknownApp, interestApplied);
    }

    private void OnLocalInterestChanged(AppKey key, string room, bool active)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        SyncPeers();
        PeerSender[] senders;
        lock (_gate)
        {
            senders = [.. _senders.Values];
        }

        var topic = new RoomTopic(key, room);
        for (var i = 0; i < senders.Length; i++)
        {
            senders[i].EnqueueInterestDelta(topic, active);
        }
    }

    private async ValueTask<(bool Applied, int IgnoredUnknown, bool Restarted)> ApplyInterestAsync(
        string peerNode,
        RoomInterestUpdate update,
        CancellationToken cancellationToken)
    {
        var ignored = 0;
        var joinFiltered = await FilterKnownListsAsync(update.Join, cancellationToken).ConfigureAwait(false);
        ignored += joinFiltered.Ignored;
        var leaveFiltered = await FilterKnownListsAsync(update.Leave, cancellationToken).ConfigureAwait(false);
        ignored += leaveFiltered.Ignored;

        var now = _timeProvider.GetTimestamp();
        var expiresAt = now + (long)(_options.InterestLeaseDuration.TotalSeconds * _timeProvider.TimestampFrequency);
        var restarted = false;

        lock (_gate)
        {
            if (!_interests.TryGetValue(peerNode, out var state))
            {
                state = new PeerInterestState(update.BootId);
                _interests[peerNode] = state;
            }
            else if (!string.Equals(state.BootId, update.BootId, StringComparison.Ordinal))
            {
                state.ResetForRestart(update.BootId);
                restarted = true;
            }

            if (update.Snapshot)
            {
                state.ApplySnapshotPart(
                    update.Sequence,
                    update.Part,
                    update.Parts,
                    joinFiltered.Topics,
                    expiresAt,
                    _options.MaxInterestAppsPerPeer,
                    _options.MaxInterestRoomsPerPeer);
            }
            else
            {
                state.ApplyDelta(
                    joinFiltered.Topics,
                    leaveFiltered.Topics,
                    expiresAt,
                    _options.MaxInterestAppsPerPeer,
                    _options.MaxInterestRoomsPerPeer);
            }
        }

        return (true, ignored, restarted);
    }

    private async ValueTask<(List<RoomTopic> Topics, int Ignored)> FilterKnownListsAsync(
        IReadOnlyList<AppRoomList>? lists,
        CancellationToken cancellationToken)
    {
        var accepted = new List<RoomTopic>();
        var ignored = 0;
        if (lists is null)
        {
            return (accepted, ignored);
        }

        for (var i = 0; i < lists.Count; i++)
        {
            var entry = lists[i];
            var key = RoomWireValidation.WireKey(entry.ProjectId, entry.App);
            if (!RoomValidation.IsValidAppKey(key))
            {
                ignored += entry.Rooms.Count;
                _metrics.RemoteRejectedInvalid();
                continue;
            }

            if (!await _knownApps.IsKnownAsync(key, cancellationToken).ConfigureAwait(false))
            {
                ignored += entry.Rooms.Count;
                _metrics.RemoteIgnoredUnknownApp();
                continue;
            }

            for (var j = 0; j < entry.Rooms.Count; j++)
            {
                var room = entry.Rooms[j];
                if (!RoomValidation.IsValidRoomName(room))
                {
                    _metrics.RemoteRejectedInvalid();
                    continue;
                }

                accepted.Add(new RoomTopic(key, room));
            }
        }

        return (accepted, ignored);
    }

    private void SyncPeers()
    {
        var peers = _discovery.GetPeers();
        List<PeerSender>? removed = null;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var present = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                if (string.Equals(peer.Node, _replication.NodeId, StringComparison.Ordinal))
                {
                    continue;
                }

                present.Add(peer.Node);
                if (!_senders.TryGetValue(peer.Node, out var existing) || !string.Equals(existing.Peer.Url, peer.Url, StringComparison.Ordinal))
                {
                    if (existing is not null)
                    {
                        removed ??= [];
                        removed.Add(existing);
                    }

                    var sender = new PeerSender(this, peer);
                    _senders[peer.Node] = sender;
                    sender.Start();
                    sender.RequestSnapshot();
                }
            }

            List<string>? staleNodes = null;
            foreach (var node in _senders.Keys)
            {
                if (!present.Contains(node))
                {
                    staleNodes ??= [];
                    staleNodes.Add(node);
                }
            }

            if (staleNodes is not null)
            {
                for (var i = 0; i < staleNodes.Count; i++)
                {
                    var node = staleNodes[i];
                    removed ??= [];
                    removed.Add(_senders[node]);
                    _senders.Remove(node);
                    _interests.Remove(node);
                }
            }
        }

        if (removed is not null)
        {
            for (var i = 0; i < removed.Count; i++)
            {
                removed[i].Dispose();
            }
        }
    }

    private async Task MonitorLoopAsync(CancellationToken cancellationToken)
    {
        var tickInterval = TimeSpan.FromMilliseconds(Math.Clamp(_options.InterestSyncInterval.TotalMilliseconds / 4, 250, 2_000));
        using var timer = new PeriodicTimer(tickInterval, _timeProvider);
        _lastSyncAttempt = _timeProvider.GetTimestamp();
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                SyncPeers();
                var now = _timeProvider.GetTimestamp();
                var syncDue = _timeProvider.GetElapsedTime(_lastSyncAttempt, now) >= _options.InterestSyncInterval;
                if (syncDue)
                {
                    _lastSyncAttempt = now;
                }

                PeerSender[] senders;
                lock (_gate)
                {
                    foreach (var state in _interests.Values)
                    {
                        state.PruneExpired(now);
                    }

                    senders = [.. _senders.Values];
                }

                if (syncDue)
                {
                    for (var i = 0; i < senders.Length; i++)
                    {
                        senders[i].RequestSnapshot();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private long NextSequence() => Interlocked.Increment(ref _sequence);

    private async Task<bool> SendBatchAsync(PeerDescriptor peer, RoomRelayRequest request, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_options.PeerRequestTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url.TrimEnd('/')}/{AppRoomsEndpoint.Path}", UriKind.Absolute));
            message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replication.NodeId);
            message.Content = JsonContent.Create(request, options: ServerJson.Options);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                _discovery.RecordSuccess(peer.Node);
                return true;
            }

            _metrics.RelaySendFailures();
            _discovery.RecordFailure(peer.Node, $"HTTP {(int)response.StatusCode}", started);
            LogSendFailure(_logger, peer.Node, (int)response.StatusCode);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            _metrics.RelaySendFailures();
            _discovery.RecordFailure(peer.Node, "timeout", started);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _metrics.RelaySendFailures();
            _discovery.RecordFailure(peer.Node, ex.GetType().Name, started);
            return false;
        }
    }

    private static async Task WaitQuietlyAsync(Task task, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [LoggerMessage(EventId = 7410, Level = LogLevel.Warning, Message = "Room relay batch to peer {PeerNode} failed with status {StatusCode}")]
    private static partial void LogSendFailure(ILogger logger, string peerNode, int statusCode);

}
