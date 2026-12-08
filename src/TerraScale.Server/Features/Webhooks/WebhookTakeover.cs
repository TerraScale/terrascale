using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookTakeover : IDisposable
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan SettleWait = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan StallThreshold = TimeSpan.FromMinutes(1);

    private readonly DocumentEngine _engine;
    private readonly PeerDiscovery? _peers;
    private readonly TimeProvider _time;
    private readonly ILogger<WebhookTakeover> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _heard = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _heardAny = new(StringComparer.Ordinal);
    private readonly IDisposable _listener;
    private readonly DateTimeOffset _startedAt;
    private readonly PeerHttpClient? _client;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _targets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _caughtUp = new(StringComparer.Ordinal);
    private DateTimeOffset _resumedAt;
    private long _lastBeat;
    private long _resumeVersion;
    private bool _settled;
    private bool _waitLogged;

    public WebhookTakeover(
        DocumentEngine engine,
        TimeProvider time,
        ILogger<WebhookTakeover> logger,
        PeerDiscovery? peers = null,
        PeerHttpClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(time);
        _engine = engine;
        _peers = peers;
        _client = client;
        _time = time;
        _logger = logger;
        _startedAt = time.GetUtcNow();
        _resumedAt = _startedAt;
        _lastBeat = time.GetTimestamp();
        _listener = engine.AddRemoteApplyListener(OnRemoteApply);
    }

    public string NodeId => _engine.NodeId;

    public DateTimeOffset StartedAt => _startedAt;

    public DateTimeOffset LastHeard(string origin) =>
        _heard.TryGetValue(origin, out var heard) && heard > _startedAt ? heard : _startedAt;

    public IReadOnlyList<string> KnownOrigins()
    {
        var origins = new HashSet<string>(_heard.Keys, StringComparer.Ordinal);
        foreach (var peer in _peers?.GetPeers() ?? [])
        {
            origins.Add(peer.Node);
        }

        origins.Remove(NodeId);
        return [.. origins.Order(StringComparer.Ordinal)];
    }

    public bool MayCover(string origin, DateTimeOffset now) => SilentLongEnough(origin, LastHeard(origin), now);

    public bool MayCoverOps(string origin, DateTimeOffset now)
    {
        var heardAny = _heardAny.TryGetValue(origin, out var any) && any > _startedAt ? any : _startedAt;
        return SilentLongEnough(origin, heardAny > LastHeard(origin) ? heardAny : LastHeard(origin), now);
    }

    private bool SilentLongEnough(string origin, DateTimeOffset lastHeard, DateTimeOffset now)
    {
        if (string.Equals(origin, NodeId, StringComparison.Ordinal) || !IsSettled())
        {
            return false;
        }

        return now - lastHeard >= Grace * (RankFor(origin) + 1);
    }

    public bool IsSettled()
    {
        Beat();
        lock (_gate)
        {
            return _settled;
        }
    }

    public void Beat()
    {
        var now = _time.GetTimestamp();
        var previous = Interlocked.Exchange(ref _lastBeat, now);
        var gap = _time.GetElapsedTime(previous, now);
        if (gap < StallThreshold)
        {
            return;
        }

        lock (_gate)
        {
            _resumedAt = _time.GetUtcNow();
            _resumeVersion++;
            _settled = false;
            _waitLogged = false;
            _targets.Clear();
            _caughtUp.Clear();
        }

        LogStalled(_logger, (long)gap.TotalSeconds);
    }

    public async ValueTask RefreshAsync(CancellationToken cancellationToken)
    {
        long version;
        lock (_gate)
        {
            if (_settled)
            {
                return;
            }

            version = _resumeVersion;
        }

        var waiting = new List<string>();
        foreach (var peer in _peers?.GetPeers() ?? [])
        {
            if (!await CaughtUpWithAsync(peer, version, cancellationToken))
            {
                waiting.Add(peer.Node);
            }
        }

        var now = _time.GetUtcNow();
        string? logWaiting = null;
        lock (_gate)
        {
            if (version != _resumeVersion)
            {
                return;
            }

            _settled = waiting.Count == 0;
            if (!_settled && !_waitLogged && now - _resumedAt >= SettleWait)
            {
                _waitLogged = true;
                logWaiting = string.Join(", ", waiting);
            }
        }

        if (logWaiting is not null)
        {
            LogSettleWaiting(_logger, logWaiting);
        }
    }

    private async ValueTask<bool> CaughtUpWithAsync(PeerDescriptor peer, long version, CancellationToken cancellationToken)
    {
        long? target;
        lock (_gate)
        {
            if (_caughtUp.Contains(peer.Node))
            {
                return true;
            }

            target = _targets.TryGetValue(peer.Node, out var known) ? known : null;
        }

        if (target is null)
        {
            if (_client is null)
            {
                return Mark(peer.Node, version);
            }

            var status = await _client.GetStatusAsync(peer, cancellationToken);
            var lastSeq = status switch
            {
                ReplicationStatusResponse response => response.Databases.FirstOrDefault(static database => database.DatabaseKey == SystemStore.SystemDb)?.LastSeq ?? 0,
                PeerUnreachable => -1,
                PeerRejected => -1,
            };
            if (lastSeq < 0)
            {
                return Mark(peer.Node, version);
            }

            lock (_gate)
            {
                if (version == _resumeVersion)
                {
                    _targets[peer.Node] = lastSeq;
                }
            }

            target = lastSeq;
        }

        var cursor = await _engine.GetPeerCursorAsync(SystemStore.SystemDb, peer.Node, cancellationToken);
        return cursor switch
        {
            long pulled => pulled >= target && Mark(peer.Node, version),
            TerraScale.Engine.StorageFailure => false,
        };
    }

    private bool Mark(string node, long version)
    {
        lock (_gate)
        {
            if (version == _resumeVersion)
            {
                _caughtUp.Add(node);
            }
        }

        return true;
    }

    public void Dispose() => _listener.Dispose();

    private int RankFor(string origin)
    {
        var self = NodeId;
        var own = Score(origin, self);
        var rank = 0;
        foreach (var peer in _peers?.GetSyncStates() ?? [])
        {
            if (!peer.Reachable
                || string.Equals(peer.Node, self, StringComparison.Ordinal)
                || string.Equals(peer.Node, origin, StringComparison.Ordinal))
            {
                continue;
            }

            var score = Score(origin, peer.Node);
            if (score > own || (score == own && string.CompareOrdinal(peer.Node, self) < 0))
            {
                rank++;
            }
        }

        return rank;
    }

    private static ulong Score(string origin, string node) =>
        BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes($"webhooks\n{origin}\n{node}")));

    private void OnRemoteApply(CommittedOpBatch batch)
    {
        try
        {
            var now = _time.GetUtcNow();
            var system = string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal);
            foreach (var entry in batch.Entries)
            {
                _heardAny[entry.OriginNode] = now;
                if (system && string.Equals(entry.Collection, WebhookStore.DeliveriesCollection, StringComparison.Ordinal))
                {
                    _heard[entry.OriginNode] = now;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogListenerFailed(_logger, ex);
        }
    }

    [LoggerMessage(EventId = 7720, Level = LogLevel.Warning, Message = "Webhook dispatcher was stalled for {Seconds}s; deliveries overdue past the takeover grace wait until this node has pulled the system database up to where every reachable peer stands")]
    private static partial void LogStalled(ILogger logger, long seconds);

    [LoggerMessage(EventId = 7724, Level = LogLevel.Warning, Message = "Webhook deliveries overdue past the takeover grace still wait until this node has pulled the system database up to where {Peers} stood when it started or resumed")]
    private static partial void LogSettleWaiting(ILogger logger, string peers);

    [LoggerMessage(EventId = 7721, Level = LogLevel.Error, Message = "Webhook takeover listener failed")]
    private static partial void LogListenerFailed(ILogger logger, Exception exception);
}
