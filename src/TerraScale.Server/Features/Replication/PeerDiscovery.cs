namespace TerraScale.Server.Features.Replication;

public sealed partial class PeerDiscovery : IDisposable
{
    public static readonly TimeSpan FileCheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FailureGrace = TimeSpan.FromSeconds(2);

    private readonly ReplicationConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PeerDiscovery> _logger;
    private readonly Lock _gate = new();
    private readonly Lock _refreshGate = new();
    private readonly List<PeerDescriptor> _envPeers;
    private readonly FileSystemWatcher? _watcher;
    private readonly Dictionary<string, PeerHealth> _health = new(StringComparer.Ordinal);
    private readonly HashSet<string> _systemSynced = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _streamIssues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _firstContact = new(StringComparer.Ordinal);
    private IReadOnlyList<PeerDescriptor> _merged;
    private DateTime _fileStamp = DateTime.MinValue;
    private long _fileLength = -1;
    private int _dirty = 1;
    private long _lastFileCheck;
    private long _version;
    private long _reachabilityChanges;
    private string? _lastRejection;
    private Action? _peersFileChanged;
    private Action<string>? _peerReachable;

    public PeerDiscovery(ReplicationConfig config, TimeProvider timeProvider, ILogger<PeerDiscovery> logger)
    {
        _config = config;
        _timeProvider = timeProvider;
        _logger = logger;
        _envPeers = config.PeersEnvRaw is { } raw ? Parse(raw, "TS_PEERS") : [];
        _merged = _envPeers;
        _watcher = config.PeersFilePath is { } path ? CreateWatcher(path) : null;
    }

    public void WhenPeersFileChanges(Action callback) => Volatile.Write(ref _peersFileChanged, callback);

    public void WhenPeerReachable(Action<string> callback) => Volatile.Write(ref _peerReachable, callback);

    private void MarkFileChanged()
    {
        Volatile.Write(ref _dirty, 1);
        Volatile.Read(ref _peersFileChanged)?.Invoke();
    }

    public bool IsConfigured => _config.PeersFilePath is not null || _config.PeersEnvRaw is not null;

    public long Version
    {
        get
        {
            RefreshFromFileIfChanged();
            return Interlocked.Read(ref _version);
        }
    }

    public long ReachabilityChanges => Interlocked.Read(ref _reachabilityChanges);

    public IReadOnlyList<PeerDescriptor> GetPeers()
    {
        RefreshFromFileIfChanged();
        lock (_gate)
        {
            return _merged;
        }
    }

    public PeerDescriptor? Find(string node)
    {
        var peers = GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            if (string.Equals(peers[i].Node, node, StringComparison.Ordinal))
            {
                return peers[i];
            }
        }

        return null;
    }

    public bool IsReachable(string node)
    {
        lock (_gate)
        {
            return !_health.TryGetValue(node, out var health) || health.Reachable;
        }
    }

    public bool HasAnsweredWithin(string node, TimeSpan limit)
    {
        lock (_gate)
        {
            return _health.TryGetValue(node, out var health)
                && health is { Reachable: true, LastSuccessStamp: not long.MinValue }
                && _timeProvider.GetElapsedTime(health.LastSuccessStamp) <= limit;
        }
    }

    public bool IsSilentFor(string node, TimeSpan limit)
    {
        lock (_gate)
        {
            return _health.TryGetValue(node, out var health)
                && !health.Reachable
                && (health.LastSuccessAt is not { } heard || _timeProvider.GetUtcNow() - heard > limit);
        }
    }

    public DateTimeOffset? FirstContactAt(string node)
    {
        lock (_gate)
        {
            return _firstContact.TryGetValue(node, out var at) ? at : null;
        }
    }

    public void NoteFileContact(string node)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            _firstContact.TryAdd(node, now);
        }
    }

    public void RecordLocalIssue(string node, string error)
    {
        lock (_gate)
        {
            var previous = _health.TryGetValue(node, out var current) ? current : new PeerHealth(true, null, null, long.MinValue);
            _health[node] = previous with { LastError = error };
            Interlocked.Increment(ref _version);
        }
    }

    public void SetStreamIssue(string node, string? issue)
    {
        lock (_gate)
        {
            if (issue is null)
            {
                if (_streamIssues.Remove(node))
                {
                    Interlocked.Increment(ref _version);
                }
            }
            else if (!_streamIssues.TryGetValue(node, out var existing) || !string.Equals(existing, issue, StringComparison.Ordinal))
            {
                _streamIssues[node] = issue;
                Interlocked.Increment(ref _version);
            }
        }
    }

    public void RecordSuccess(string node)
    {
        var now = _timeProvider.GetUtcNow();
        var stamp = _timeProvider.GetTimestamp();
        var becameReachable = false;
        lock (_gate)
        {
            _firstContact.TryAdd(node, now);
            if (_health.TryGetValue(node, out var previous) && !previous.Reachable)
            {
                Interlocked.Increment(ref _reachabilityChanges);
                becameReachable = true;
            }

            _health[node] = new PeerHealth(true, now, null, stamp);
            Interlocked.Increment(ref _version);
        }

        if (becameReachable)
        {
            Volatile.Read(ref _peerReachable)?.Invoke(node);
        }
    }

    public void RecordFailure(string node, string error, long startedAt)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            _firstContact.TryAdd(node, now);
            var previous = _health.TryGetValue(node, out var current) ? current : new PeerHealth(true, null, null, long.MinValue);
            var next = previous.LastSuccessStamp != long.MinValue
                && _timeProvider.GetElapsedTime(previous.LastSuccessStamp, startedAt) < FailureGrace
                ? previous with { LastError = error }
                : previous with { Reachable = false, LastError = error };
            if (previous.Reachable && !next.Reachable)
            {
                Interlocked.Increment(ref _reachabilityChanges);
            }

            _health[node] = next;
            Interlocked.Increment(ref _version);
        }
    }

    public void RecordSystemSyncFinished(string node)
    {
        lock (_gate)
        {
            if (_systemSynced.Add(node))
            {
                Interlocked.Increment(ref _version);
            }
        }
    }

    public bool HasFinishedSystemSyncWithEveryPeer()
    {
        var peers = GetPeers();
        lock (_gate)
        {
            for (var i = 0; i < peers.Count; i++)
            {
                if (!_systemSynced.Contains(peers[i].Node))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public IReadOnlyList<PeerSyncState> GetSyncStates()
    {
        var peers = GetPeers();
        var states = new PeerSyncState[peers.Count];
        lock (_gate)
        {
            for (var i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                var streamIssue = _streamIssues.GetValueOrDefault(peer.Node);
                states[i] = _health.TryGetValue(peer.Node, out var health)
                    ? new PeerSyncState(peer.Node, peer.Region, peer.Url, health.Reachable, health.LastSuccessAt, health.LastError ?? streamIssue)
                    : new PeerSyncState(peer.Node, peer.Region, peer.Url, true, null, streamIssue);
            }
        }

        return states;
    }

    public void Dispose() => _watcher?.Dispose();

    private void RefreshFromFileIfChanged()
    {
        if (_config.PeersFilePath is not { } path)
        {
            return;
        }

        if (!RefreshDue())
        {
            return;
        }

        lock (_refreshGate)
        {
            if (RefreshDue())
            {
                var started = _timeProvider.GetTimestamp();
                RefreshFromFile(path);
                Interlocked.Exchange(ref _lastFileCheck, started);
            }
        }
    }

    private bool RefreshDue()
    {
        var last = Interlocked.Read(ref _lastFileCheck);
        return Volatile.Read(ref _dirty) != 0
            || last == 0
            || _timeProvider.GetElapsedTime(last, _timeProvider.GetTimestamp()) >= FileCheckInterval;
    }

    private void RefreshFromFile(string path)
    {
        var dirty = Interlocked.Exchange(ref _dirty, 0) == 1;
        if (!TryReadStamp(path, out var stamp, out var length))
        {
            Volatile.Write(ref _dirty, 1);
            return;
        }

        bool changed;
        lock (_gate)
        {
            changed = dirty || stamp != _fileStamp || length != _fileLength;
        }

        if (!changed)
        {
            return;
        }

        if (length < 0)
        {
            Apply([], stamp, length);
            return;
        }

        if (!TryReadFile(path, out var content))
        {
            Volatile.Write(ref _dirty, 1);
            return;
        }

        if (!TryParseFile(content, out var filePeers))
        {
            LogMalformedPeersFile(_logger, path);
            lock (_gate)
            {
                _fileStamp = stamp;
                _fileLength = length;
            }

            return;
        }

        Apply(filePeers, stamp, length);
    }

    private void Apply(IReadOnlyList<PeerDescriptor> filePeers, DateTime stamp, long length)
    {
        var merged = new List<PeerDescriptor>(filePeers.Count + _envPeers.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < filePeers.Count; i++)
        {
            if (seen.Add(filePeers[i].Node))
            {
                merged.Add(filePeers[i]);
            }
        }

        for (var i = 0; i < _envPeers.Count; i++)
        {
            if (seen.Add(_envPeers[i].Node))
            {
                merged.Add(_envPeers[i]);
            }
        }

        lock (_gate)
        {
            _merged = merged;
            _fileStamp = stamp;
            _fileLength = length;
            Interlocked.Increment(ref _version);
        }
    }

    private FileSystemWatcher? CreateWatcher(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is null || !Directory.Exists(directory))
        {
            return null;
        }

        try
        {
            var watcher = new FileSystemWatcher(directory, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
            };
            watcher.Changed += (_, _) => MarkFileChanged();
            watcher.Created += (_, _) => MarkFileChanged();
            watcher.Deleted += (_, _) => MarkFileChanged();
            watcher.Renamed += (_, _) => MarkFileChanged();
            watcher.Error += (_, _) => MarkFileChanged();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryReadStamp(string path, out DateTime stamp, out long length)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                stamp = DateTime.MinValue;
                length = -1;
                return true;
            }

            stamp = info.LastWriteTimeUtc;
            length = info.Length;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stamp = DateTime.MinValue;
            length = -1;
            return false;
        }
    }

    private static bool TryReadFile(string path, out string content)
    {
        try
        {
            content = File.ReadAllText(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            content = string.Empty;
            return false;
        }
    }

    private bool TryParseFile(string content, out IReadOnlyList<PeerDescriptor> peers)
    {
        if (!PeerListParser.TryParsePeers(content, PeerListParser.AllowInsecurePeers, out var parsed, out var rejected, _config.NodeId))
        {
            peers = [];
            return false;
        }

        ReportRejected(_config.PeersFilePath ?? "TS_PEERS_FILE", rejected);
        peers = ExcludeSelf(parsed);
        return true;
    }

    private List<PeerDescriptor> Parse(string raw, string source)
    {
        if (!PeerListParser.TryParsePeers(raw, PeerListParser.AllowInsecurePeers, out var parsed, out var rejected, _config.NodeId))
        {
            LogMalformedPeersFile(_logger, source);
            return [];
        }

        ReportRejected(source, rejected);
        return ExcludeSelf(parsed);
    }

    private void ReportRejected(string source, IReadOnlyList<string> rejected)
    {
        if (rejected.Count == 0)
        {
            return;
        }

        var summary = string.Join("; ", rejected);
        if (string.Equals(Interlocked.Exchange(ref _lastRejection, summary), summary, StringComparison.Ordinal))
        {
            return;
        }

        LogRejectedPeers(_logger, source, rejected.Count, summary);
    }

    private List<PeerDescriptor> ExcludeSelf(IReadOnlyList<PeerDescriptor> raw)
    {
        var peers = new List<PeerDescriptor>(raw.Count);
        for (var i = 0; i < raw.Count; i++)
        {
            if (string.Equals(raw[i].Node, _config.NodeId, StringComparison.Ordinal)
                || string.Equals(raw[i].Url, _config.PublicUrl, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            peers.Add(raw[i]);
        }

        return peers;
    }

    private readonly record struct PeerHealth(bool Reachable, DateTimeOffset? LastSuccessAt, string? LastError, long LastSuccessStamp);

    [LoggerMessage(EventId = 7120, Level = LogLevel.Warning, Message = "Peer list from {Source} is malformed JSON; keeping the previous peer set")]
    private static partial void LogMalformedPeersFile(ILogger logger, string source);

    [LoggerMessage(EventId = 7121, Level = LogLevel.Warning, Message = "Peer list from {Source} rejected {Count} peer(s): {Reasons}")]
    private static partial void LogRejectedPeers(ILogger logger, string source, int count, string reasons);
}
