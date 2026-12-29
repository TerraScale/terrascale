using System.Net.Http.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

public sealed partial class AppCacheRelay : IHostedService, IDisposable
{
    private readonly AppResponseCache _cache;
    private readonly PeerDiscovery _discovery;
    private readonly ReplicationConfig _replication;
    private readonly Func<AppKey, CancellationToken, ValueTask<bool>> _knownApp;
    private readonly AppCacheOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AppCacheRelay> _logger;
    private readonly AppCacheMetrics _metrics;
    private readonly HttpClient _http;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PeerSender> _senders = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _monitorTask;
    private int _started;
    private int _disposed;

    public AppCacheRelay(
        AppResponseCache cache,
        PeerDiscovery discovery,
        ReplicationConfig replication,
        TimeProvider timeProvider,
        ILogger<AppCacheRelay> logger,
        Func<AppKey, CancellationToken, ValueTask<bool>>? knownApp = null,
        AppCacheOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(replication);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _cache = cache;
        _discovery = discovery;
        _replication = replication;
        _knownApp = knownApp ?? (static (_, _) => ValueTask.FromResult(true));
        _options = options ?? cache.Options;
        _timeProvider = timeProvider;
        _logger = logger;
        _metrics = cache.Metrics;
        _http = InternalPeerHttpFactory.CreateClient(
            connectTimeout: _options.PeerConnectTimeout,
            maxConnectionsPerServer: 4);
        _cache.AttachRelay(this);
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

        _cache.AttachRelay(null);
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

        _cache.AttachRelay(null);
        _shutdown.Cancel();

        PeerSender[] senders;
        lock (_gate)
        {
            senders = [.. _senders.Values];
            _senders.Clear();
        }

        for (var i = 0; i < senders.Length; i++)
        {
            senders[i].Dispose();
        }

        _http.Dispose();
        _shutdown.Dispose();
    }

    internal void EnqueuePurge(AppKey key, IReadOnlyList<string>? tags, IReadOnlyList<string>? paths, string? tenant = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        SyncPeers();
        PeerSender[] senders;
        lock (_gate)
        {
            if (_senders.Count == 0)
            {
                return;
            }

            senders = [.. _senders.Values];
        }

        var message = new CachePurgeRelayMessage(key.ProjectId, key.Name, tags, paths, Hop: 1, Tenant: tenant);
        for (var i = 0; i < senders.Length; i++)
        {
            senders[i].Enqueue(message);
        }
    }

    public async ValueTask<CachePurgeRelayResponse> ReceiveBatchAsync(
        string? headerNode,
        CachePurgeRelayRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new CachePurgeRelayResponse("accepted", 0, 0);
        }

        var peerNode = !string.IsNullOrEmpty(headerNode) ? headerNode : request.OriginNode;
        if (string.Equals(request.OriginNode, _replication.NodeId, StringComparison.Ordinal)
            || string.Equals(peerNode, _replication.NodeId, StringComparison.Ordinal))
        {
            _metrics.RelayIgnoredLoop();
            return new CachePurgeRelayResponse("accepted", 0, 0);
        }

        var accepted = 0;
        var ignoredUnknown = 0;
        for (var i = 0; i < request.Messages.Count; i++)
        {
            var wire = request.Messages[i];
            if (wire is null)
            {
                _metrics.RelayRejectedInvalid();
                continue;
            }

            if (wire.Hop != 1)
            {
                _metrics.RelayIgnoredLoop();
                continue;
            }

            var key = new AppKey(wire.ProjectId, wire.App);
            if (!AppCacheValidation.IsValidAppKey(key))
            {
                _metrics.RelayRejectedInvalid();
                continue;
            }

            if (wire.Tenant is not null && !AppCacheValidation.IsValidTenant(wire.Tenant))
            {
                _metrics.RelayRejectedInvalid();
                continue;
            }

            if (!AppCachePurgeWireValidation.TryNormalizeSelectors(wire.Tags, wire.Paths, _options, out var tags, out var paths, out _))
            {
                _metrics.RelayRejectedInvalid();
                continue;
            }

            if (!await _knownApp(key, cancellationToken).ConfigureAwait(false))
            {
                ignoredUnknown++;
                _metrics.RelayIgnoredUnknownApp();
                continue;
            }

            _cache.PurgeRemote(key, tags.Count > 0 ? tags : null, paths.Count > 0 ? paths : null, wire.Tenant);
            accepted++;
        }

        return new CachePurgeRelayResponse("accepted", accepted, ignoredUnknown);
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
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                SyncPeers();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> SendBatchAsync(PeerDescriptor peer, CachePurgeRelayRequest request, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_options.PeerRequestTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url.TrimEnd('/')}/{AppCacheRelayEndpoint.Path}", UriKind.Absolute));
            message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replication.NodeId);
            message.Content = JsonContent.Create(request, options: ServerJson.Options);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                _discovery.RecordSuccess(peer.Node);
                return true;
            }

            _metrics.RelaySendFailure();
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
            _metrics.RelaySendFailure();
            _discovery.RecordFailure(peer.Node, "timeout", started);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _metrics.RelaySendFailure();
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

    private sealed class PeerSender(AppCacheRelay owner, PeerDescriptor peer) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Queue<CachePurgeRelayMessage> _messages = new();
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly CancellationTokenSource _stop = new();
        private TimeSpan _backoff;
        private Task? _loop;
        private int _disposed;

        public PeerDescriptor Peer { get; } = peer;

        public void Start() => _loop = Task.Run(() => RunAsync(_stop.Token));

        public void Enqueue(CachePurgeRelayMessage message)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (_messages.Count >= owner._options.PeerQueueCapacity)
                {
                    _messages.Dequeue();
                    owner._metrics.RelayDroppedOldest();
                }

                _messages.Enqueue(message);
                owner._metrics.RelayEnqueued();
            }

            Wake();
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _stop.CancelAsync().ConfigureAwait(false);
            if (_loop is { } loop)
            {
                await WaitQuietlyAsync(loop, cancellationToken).ConfigureAwait(false);
            }

            _stop.Dispose();
            _signal.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _stop.Cancel();
            _stop.Dispose();
            _signal.Dispose();
        }

        private void Wake()
        {
            if (_signal.CurrentCount == 0)
            {
                try
                {
                    _signal.Release();
                }
                catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
                {
                }
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (owner._options.PeerBatchDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(owner._options.PeerBatchDelay, owner._timeProvider, cancellationToken).ConfigureAwait(false);
                    }

                    while (!cancellationToken.IsCancellationRequested && TryBuildBatch(out var batch))
                    {
                        var sent = await owner.SendBatchAsync(Peer, batch, cancellationToken).ConfigureAwait(false);
                        if (sent)
                        {
                            _backoff = TimeSpan.Zero;
                            owner._metrics.RelayBatchSent(batch.Messages.Count);
                        }
                        else
                        {
                            _backoff = _backoff == TimeSpan.Zero
                                ? owner._options.DeadPeerBackoffInitial
                                : TimeSpan.FromMilliseconds(Math.Min(_backoff.TotalMilliseconds * 2, owner._options.DeadPeerBackoffMax.TotalMilliseconds));
                            await Task.Delay(_backoff, owner._timeProvider, cancellationToken).ConfigureAwait(false);
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        private bool TryBuildBatch(out CachePurgeRelayRequest request)
        {
            List<CachePurgeRelayMessage>? messages = null;
            lock (_gate)
            {
                while (_messages.Count > 0 && (messages?.Count ?? 0) < owner._options.MaxBatchMessages)
                {
                    messages ??= [];
                    messages.Add(_messages.Dequeue());
                }
            }

            if (messages is null)
            {
                request = null!;
                return false;
            }

            request = new CachePurgeRelayRequest(owner._replication.NodeId, messages);
            return true;
        }
    }

    [LoggerMessage(EventId = 7420, Level = LogLevel.Warning, Message = "Cache purge relay batch to peer {PeerNode} failed with status {StatusCode}")]
    private static partial void LogSendFailure(ILogger logger, string peerNode, int statusCode);
}
