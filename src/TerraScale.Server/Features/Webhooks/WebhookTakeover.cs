using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed record WebhookSettleHold(bool Held, DateTimeOffset? Since, string? WaitingFor);

public sealed partial class WebhookTakeover : IDisposable
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan SettleWait = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan SettleLogInterval = TimeSpan.FromMinutes(5);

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
    private readonly Dictionary<string, PeerWait> _waits = new(StringComparer.Ordinal);
    private readonly HashSet<string> _caughtUp = new(StringComparer.Ordinal);
    private DateTimeOffset _resumedAt;
    private DateTimeOffset _waitLoggedAt = DateTimeOffset.MinValue;
    private long _lastBeat;
    private long _resumeVersion;
    private bool _beating;
    private bool _settled;
    private string? _waitingFor;

    private readonly record struct PeerWait(long? Target, long? Pulled, DateTimeOffset ProgressAt);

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
        _listener = engine.AddRemoteApplyListener(OnRemoteApply);
    }

    public string NodeId => _engine.NodeId;

    public DateTimeOffset StartedAt => _startedAt;

    public DateTimeOffset LastHeard(string origin) =>
        _heard.TryGetValue(origin, out var heard) && heard > _startedAt ? heard : _startedAt;

    public DateTimeOffset? HeardThisRun(string origin) =>
        _heardAny.TryGetValue(origin, out var any) && any > _startedAt ? any : null;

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

    public WebhookSettleHold Hold()
    {
        lock (_gate)
        {
            return _settled ? new WebhookSettleHold(false, null, null) : new WebhookSettleHold(true, _resumedAt, _waitingFor);
        }
    }

    public void Begin()
    {
        Volatile.Write(ref _lastBeat, _time.GetTimestamp());
        Volatile.Write(ref _beating, true);
    }

    public void Beat()
    {
        if (!Volatile.Read(ref _beating))
        {
            return;
        }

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
            _waitLoggedAt = DateTimeOffset.MinValue;
            _waitingFor = null;
            _waits.Clear();
            _caughtUp.Clear();
        }

        LogStalled(_logger, (long)gap.TotalSeconds);
    }

    public async ValueTask<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        long version;
        lock (_gate)
        {
            if (_settled)
            {
                return false;
            }

            version = _resumeVersion;
        }

        var waiting = new List<string>();
        foreach (var peer in _peers?.GetPeers() ?? [])
        {
            if (await CaughtUpWithAsync(peer, version, cancellationToken) is { } waitingFor)
            {
                waiting.Add(waitingFor);
            }
        }

        var now = _time.GetUtcNow();
        string? logWaiting = null;
        lock (_gate)
        {
            if (version != _resumeVersion)
            {
                return false;
            }

            _settled = waiting.Count == 0;
            _waitingFor = _settled ? null : string.Join(", ", waiting);
            if (!_settled && now - _resumedAt >= SettleWait && now - _waitLoggedAt >= SettleLogInterval)
            {
                _waitLoggedAt = now;
                logWaiting = _waitingFor;
            }
        }

        if (logWaiting is not null)
        {
            LogSettleWaiting(_logger, logWaiting);
        }

        return waiting.Count == 0;
    }

    private async ValueTask<string?> CaughtUpWithAsync(PeerDescriptor peer, long version, CancellationToken cancellationToken)
    {
        PeerWait wait;
        lock (_gate)
        {
            if (_caughtUp.Contains(peer.Node))
            {
                return null;
            }

            wait = _waits.TryGetValue(peer.Node, out var known) ? known : new PeerWait(null, null, _resumedAt);
        }

        if (_client is null)
        {
            Mark(peer.Node, version);
            return null;
        }

        if (wait.Target is null)
        {
            var status = await _client.GetStatusAsync(peer, cancellationToken);
            long? answered = status switch
            {
                ReplicationStatusResponse response => response.Databases.FirstOrDefault(static database => database.DatabaseKey == SystemStore.SystemDb)?.LastSeq ?? 0,
                PeerUnreachable => null,
                PeerRejected => null,
            };
            if (answered is { } lastSeq)
            {
                wait = new PeerWait(lastSeq, null, _time.GetUtcNow());
            }
        }

        if (wait.Target is { } target)
        {
            var cursor = await _engine.GetPeerCursorAsync(SystemStore.SystemDb, peer.Node, cancellationToken);
            long? pulled = cursor switch
            {
                long value => value,
                TerraScale.Engine.StorageFailure => null,
            };
            if (pulled >= target)
            {
                Mark(peer.Node, version);
                return null;
            }

            if (pulled is { } now && wait.Pulled is { } before && now > before)
            {
                wait = wait with { Pulled = now, ProgressAt = _time.GetUtcNow() };
            }
            else if (pulled is { } first && wait.Pulled is null)
            {
                wait = wait with { Pulled = first };
            }
        }

        var stuck = _time.GetUtcNow() - wait.ProgressAt;
        var described = Describe(peer.Node, wait);
        if (stuck >= Grace)
        {
            Mark(peer.Node, version);
            LogStoppedWaiting(_logger, described, (long)stuck.TotalMinutes);
            return null;
        }

        lock (_gate)
        {
            if (version == _resumeVersion)
            {
                _waits[peer.Node] = wait;
            }
        }

        return described;
    }

    private static string Describe(string node, PeerWait wait) => wait switch
    {
        { Target: { } target, Pulled: { } pulled } => string.Create(CultureInfo.InvariantCulture, $"{node} (target {target}, pulled {pulled})"),
        { Target: { } target } => string.Create(CultureInfo.InvariantCulture, $"{node} (target {target}, pulled unknown)"),
        _ => $"{node} (no status answer)",
    };

    private void Mark(string node, long version)
    {
        lock (_gate)
        {
            if (version == _resumeVersion)
            {
                _caughtUp.Add(node);
                _waits.Remove(node);
            }
        }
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

    [LoggerMessage(EventId = 7724, Level = LogLevel.Warning, Message = "Webhook deliveries overdue past the takeover grace, and events older than it without a delivery, still wait until this node has pulled the system database up to where these peers stood when it started or resumed: {Peers}")]
    private static partial void LogSettleWaiting(ILogger logger, string peers);

    [LoggerMessage(EventId = 7725, Level = LogLevel.Warning, Message = "Webhook deliveries stopped waiting for peer {Peer} after {Minutes} minutes without a status answer or pull progress from it; overdue deliveries and old events of this node go out now")]
    private static partial void LogStoppedWaiting(ILogger logger, string peer, long minutes);

    [LoggerMessage(EventId = 7721, Level = LogLevel.Error, Message = "Webhook takeover listener failed")]
    private static partial void LogListenerFailed(ILogger logger, Exception exception);
}
