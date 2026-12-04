using System.Text.Json;

namespace TerraScale.Server.Features.Replication;

public sealed class PeerDiscovery : IDisposable
{
    private static readonly char[] EntrySeparators = [',', '\n', '\r', ';'];

    private readonly ReplicationConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<PeerDescriptor> _envPeers;
    private readonly FileSystemWatcher? _watcher;
    private readonly Dictionary<string, PeerHealth> _health = new(StringComparer.Ordinal);
    private IReadOnlyList<PeerDescriptor> _merged;
    private DateTime _fileStamp = DateTime.MinValue;
    private long _fileLength = -1;
    private int _dirty = 1;

    public PeerDiscovery(ReplicationConfig config, TimeProvider timeProvider)
    {
        _config = config;
        _timeProvider = timeProvider;
        _envPeers = config.PeersEnvRaw is { } raw ? Parse(raw) : [];
        _merged = _envPeers;
        _watcher = config.PeersFilePath is { } path ? CreateWatcher(path) : null;
    }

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

    public void Record(string node, string? error)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (error is null)
            {
                _health[node] = new PeerHealth(true, now, null);
                return;
            }

            var lastSuccess = _health.TryGetValue(node, out var previous) ? previous.LastSuccessAt : null;
            _health[node] = new PeerHealth(false, lastSuccess, error);
        }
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
                states[i] = _health.TryGetValue(peer.Node, out var health)
                    ? new PeerSyncState(peer.Node, peer.Region, peer.Url, health.Reachable, health.LastSuccessAt, health.LastError)
                    : new PeerSyncState(peer.Node, peer.Region, peer.Url, true, null, null);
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
            watcher.Changed += (_, _) => Volatile.Write(ref _dirty, 1);
            watcher.Created += (_, _) => Volatile.Write(ref _dirty, 1);
            watcher.Deleted += (_, _) => Volatile.Write(ref _dirty, 1);
            watcher.Renamed += (_, _) => Volatile.Write(ref _dirty, 1);
            watcher.Error += (_, _) => Volatile.Write(ref _dirty, 1);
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
        var trimmed = content.Trim();
        if (trimmed.Length == 0)
        {
            peers = [];
            return true;
        }

        if (trimmed[0] is '[' or '{')
        {
            return TryParseJson(trimmed, out peers);
        }

        peers = Parse(trimmed);
        return true;
    }

    private bool TryParseJson(string json, out IReadOnlyList<PeerDescriptor> peers)
    {
        try
        {
            IReadOnlyList<PeerDescriptor>? raw = json[0] == '['
                ? JsonSerializer.Deserialize(json, ReplicationJsonContext.Default.ListPeerDescriptor)
                : JsonSerializer.Deserialize(json, ReplicationJsonContext.Default.PeersFileDocument)?.Peers;
            peers = raw is null ? [] : Normalize(raw);
            return true;
        }
        catch (JsonException)
        {
            peers = [];
            return false;
        }
    }

    private List<PeerDescriptor> Parse(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length > 0 && trimmed[0] is '[' or '{' && TryParseJson(trimmed, out var jsonPeers))
        {
            return [.. jsonPeers];
        }

        var candidates = new List<PeerDescriptor>();
        var entries = trimmed.Split(EntrySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i].StartsWith('#'))
            {
                continue;
            }

            var parts = entries[i].Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
            {
                candidates.Add(new PeerDescriptor(parts[0], string.Empty, parts[1]));
            }
        }

        return Normalize(candidates);
    }

    private List<PeerDescriptor> Normalize(IReadOnlyList<PeerDescriptor> raw)
    {
        var peers = new List<PeerDescriptor>(raw.Count);
        for (var i = 0; i < raw.Count; i++)
        {
            if (raw[i] is not { } candidate || string.IsNullOrWhiteSpace(candidate.Node) || string.IsNullOrWhiteSpace(candidate.Url))
            {
                continue;
            }

            var node = candidate.Node.Trim();
            var url = candidate.Url.Trim().TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            if (string.Equals(node, _config.NodeId, StringComparison.Ordinal)
                || string.Equals(url, _config.PublicUrl, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var region = string.IsNullOrWhiteSpace(candidate.Region) ? DeriveRegion(node) : candidate.Region.Trim();
            peers.Add(new PeerDescriptor(node, region, url));
        }

        return peers;
    }

    private static string DeriveRegion(string node)
    {
        var dash = node.IndexOf('-', StringComparison.Ordinal);
        return dash > 0 ? node[..dash] : node;
    }

    private readonly record struct PeerHealth(bool Reachable, DateTimeOffset? LastSuccessAt, string? LastError);
}
