using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed record ChangeIndexMark(string Incarnation, long Generation, bool Ready);

public sealed record ChangeIndexRow(string DatabaseKey, long Generation, long LastSeq, long MaxHlc, long RestoreEpoch, bool Cold)
{
    public IReadOnlyDictionary<string, long>? Cursors { get; init; }

    public long CursorFor(string node) => Cursors is { } cursors && cursors.TryGetValue(node, out var seq) ? seq : -1;
}

public sealed record ChangeIndexPage(string Node, string Incarnation, long Generation, IReadOnlyList<ChangeIndexRow> Rows, bool More);

public sealed record ChangeIndexPeer(string Node, string Region, string Url, string Incarnation, long Mark, DateTimeOffset? DepartedAt)
{
    public PeerDescriptor Descriptor => new(Node, Region, Url);
}

public sealed partial class ReplicationChangeIndex : IDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _rows = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentQueue<Entry> _dirty = new();
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, ChangeIndexPeer> _peers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtyPeers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _behind = new(StringComparer.Ordinal);
    private readonly List<(string DatabaseKey, string Node, bool Add)> _behindChanges = [];
    private readonly Dictionary<string, int> _behindPerNode = new(StringComparer.Ordinal);
    private int _behindCount;
    private int _ready;
    private int _closed;

    public string Incarnation { get; private set; } = string.Empty;

    public bool NeedsRecovery { get; private set; }

    public bool Ready => Volatile.Read(ref _ready) == 1;

    public long DurableGeneration => Interlocked.Read(ref _durableGeneration);

    public ChangeIndexMark Mark => new(Incarnation, DurableGeneration, Ready);

    public int BehindCount => Volatile.Read(ref _behindCount);

    public void MarkReady() => Volatile.Write(ref _ready, 1);

    public void NoteChange(string databaseKey, long seq, long hlc)
    {
        var entry = _rows.GetOrAdd(databaseKey, static key => new Entry(key));
        lock (entry.Gate)
        {
            entry.LastSeq = Math.Max(entry.LastSeq, seq);
            entry.MaxHlc = Math.Max(entry.MaxHlc, hlc);
            entry.Cold = false;
            entry.Removed = false;
        }

        MarkDirty(entry);
    }

    public void NoteSummary(DatabaseReplicationSummary summary, bool cold)
    {
        var entry = _rows.GetOrAdd(summary.DatabaseKey, static key => new Entry(key));
        var changed = false;
        lock (entry.Gate)
        {
            changed = entry.Removed
                || entry.LastSeq != summary.LastSeq
                || entry.MaxHlc != summary.MaxHlc
                || entry.RestoreEpoch != summary.RestoreEpoch
                || entry.Cold != cold;
            entry.LastSeq = summary.LastSeq;
            entry.MaxHlc = summary.MaxHlc;
            entry.RestoreEpoch = summary.RestoreEpoch;
            entry.Cold = cold;
            entry.Removed = false;
            if (summary.PeerCursors.Count > 0)
            {
                entry.Cursors ??= new Dictionary<string, long>(StringComparer.Ordinal);
                for (var i = 0; i < summary.PeerCursors.Count; i++)
                {
                    var cursor = summary.PeerCursors[i];
                    changed |= !entry.Cursors.TryGetValue(cursor.PeerNode, out var known) || known != cursor.LastSeq;
                    entry.Cursors[cursor.PeerNode] = cursor.LastSeq;
                }
            }
        }

        if (changed)
        {
            MarkDirty(entry);
        }
    }

    public void NoteCursor(string databaseKey, string node, long seq)
    {
        if (seq < 0 || !_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            entry.Cursors ??= new Dictionary<string, long>(StringComparer.Ordinal);
            if (entry.Cursors.TryGetValue(node, out var known) && known == seq)
            {
                return;
            }

            entry.Cursors[node] = seq;
        }

        MarkDirty(entry);
    }

    public void NoteRestored(string databaseKey, long restoreEpoch, long lastSeq)
    {
        var entry = _rows.GetOrAdd(databaseKey, static key => new Entry(key));
        lock (entry.Gate)
        {
            entry.RestoreEpoch = restoreEpoch;
            entry.LastSeq = lastSeq;
            entry.Cold = false;
            entry.Removed = false;
            entry.Cursors = null;
        }

        MarkDirty(entry);
    }

    public void NoteResidency(string databaseKey, bool cold)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            if (entry.Cold == cold || entry.Removed)
            {
                return;
            }

            entry.Cold = cold;
        }

        MarkDirty(entry);
    }

    public void NoteColdState(string databaseKey, long lastSeq, long maxHlc, long restoreEpoch)
    {
        var entry = _rows.GetOrAdd(databaseKey, static key => new Entry(key));
        lock (entry.Gate)
        {
            if (!entry.Removed && entry.Cold && entry.LastSeq == lastSeq && entry.RestoreEpoch == restoreEpoch)
            {
                return;
            }

            entry.LastSeq = lastSeq;
            entry.MaxHlc = Math.Max(entry.MaxHlc, maxHlc);
            entry.RestoreEpoch = restoreEpoch;
            entry.Cold = true;
            entry.Removed = false;
        }

        MarkDirty(entry);
    }

    public void Remove(string databaseKey)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            entry.Removed = true;
        }

        MarkDirty(entry);
        ClearBehind(databaseKey);
    }

    public ChangeIndexRow? Get(string databaseKey)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return null;
        }

        lock (entry.Gate)
        {
            return entry.Removed ? null : entry.ToRow(includeCursors: true);
        }
    }

    public IReadOnlyList<string> Keys()
    {
        var keys = new List<string>(_rows.Count);
        foreach (var pair in _rows)
        {
            keys.Add(pair.Key);
        }

        return keys;
    }

    public ChangeIndexPeer? GetPeer(string node)
    {
        lock (_stateLock)
        {
            return _peers.TryGetValue(node, out var peer) ? peer : null;
        }
    }

    public IReadOnlyList<ChangeIndexPeer> Peers()
    {
        lock (_stateLock)
        {
            return [.. _peers.Values];
        }
    }

    public void TrackPeer(PeerDescriptor peer)
    {
        lock (_stateLock)
        {
            if (_peers.TryGetValue(peer.Node, out var known)
                && known.DepartedAt is null
                && string.Equals(known.Url, peer.Url, StringComparison.Ordinal)
                && string.Equals(known.Region, peer.Region, StringComparison.Ordinal))
            {
                return;
            }

            _peers[peer.Node] = known is null
                ? new ChangeIndexPeer(peer.Node, peer.Region, peer.Url, string.Empty, 0, null)
                : known with { Region = peer.Region, Url = peer.Url, DepartedAt = null };
            _dirtyPeers.Add(peer.Node);
        }
    }

    public void SetPeerMark(string node, string incarnation, long mark)
    {
        lock (_stateLock)
        {
            if (_peers.TryGetValue(node, out var known) && (known.Mark != mark || !string.Equals(known.Incarnation, incarnation, StringComparison.Ordinal)))
            {
                _peers[node] = known with { Incarnation = incarnation, Mark = mark };
                _dirtyPeers.Add(node);
            }
        }
    }

    public void DepartPeer(string node, DateTimeOffset at)
    {
        lock (_stateLock)
        {
            if (_peers.TryGetValue(node, out var known) && known.DepartedAt is null)
            {
                _peers[node] = known with { DepartedAt = at };
                _dirtyPeers.Add(node);
            }
        }
    }

    public void ForgetPeer(string node)
    {
        lock (_stateLock)
        {
            if (_peers.Remove(node))
            {
                _dirtyPeers.Add(node);
            }

            foreach (var (databaseKey, nodes) in _behind)
            {
                if (nodes.Remove(node))
                {
                    _behindChanges.Add((databaseKey, node, false));
                }
            }

            _behindPerNode.Remove(node);
            PruneBehindLocked();
        }
    }

    public bool AddBehind(string databaseKey, string node)
    {
        lock (_stateLock)
        {
            if (!_behind.TryGetValue(databaseKey, out var nodes))
            {
                nodes = new HashSet<string>(StringComparer.Ordinal);
                _behind[databaseKey] = nodes;
            }

            if (!nodes.Add(node))
            {
                return false;
            }

            _behindChanges.Add((databaseKey, node, true));
            CountBehindLocked(node, 1);
            Volatile.Write(ref _behindCount, _behind.Count);
            return true;
        }
    }

    public void RemoveBehind(string databaseKey, string node)
    {
        lock (_stateLock)
        {
            if (_behind.TryGetValue(databaseKey, out var nodes) && nodes.Remove(node))
            {
                _behindChanges.Add((databaseKey, node, false));
                CountBehindLocked(node, -1);
                PruneBehindLocked();
            }
        }
    }

    public string[] BehindPeers(string databaseKey)
    {
        lock (_stateLock)
        {
            return _behind.TryGetValue(databaseKey, out var nodes) ? [.. nodes] : [];
        }
    }

    public int BehindCountFor(string node)
    {
        lock (_stateLock)
        {
            return _behindPerNode.GetValueOrDefault(node);
        }
    }

    public List<string> BehindKeysAfter(string? after, int limit)
    {
        lock (_stateLock)
        {
            var keys = new List<string>(Math.Min(limit, _behind.Count));
            foreach (var key in _behind.Keys)
            {
                if (after is null || string.CompareOrdinal(key, after) > 0)
                {
                    keys.Add(key);
                }
            }

            keys.Sort(StringComparer.Ordinal);
            if (keys.Count > limit)
            {
                keys.RemoveRange(limit, keys.Count - limit);
            }

            return keys;
        }
    }

    private void ClearBehind(string databaseKey)
    {
        lock (_stateLock)
        {
            if (_behind.TryGetValue(databaseKey, out var nodes))
            {
                foreach (var node in nodes)
                {
                    _behindChanges.Add((databaseKey, node, false));
                    CountBehindLocked(node, -1);
                }

                nodes.Clear();
                PruneBehindLocked();
            }
        }
    }

    private void CountBehindLocked(string node, int delta)
    {
        var count = _behindPerNode.GetValueOrDefault(node) + delta;
        if (count > 0)
        {
            _behindPerNode[node] = count;
        }
        else
        {
            _behindPerNode.Remove(node);
        }
    }

    private void PruneBehindLocked()
    {
        List<string>? empty = null;
        foreach (var (databaseKey, nodes) in _behind)
        {
            if (nodes.Count == 0)
            {
                (empty ??= []).Add(databaseKey);
            }
        }

        if (empty is not null)
        {
            for (var i = 0; i < empty.Count; i++)
            {
                _behind.Remove(empty[i]);
            }
        }

        Volatile.Write(ref _behindCount, _behind.Count);
    }

    private void MarkDirty(Entry entry)
    {
        if (Interlocked.Exchange(ref entry.Dirty, 1) == 0)
        {
            _dirty.Enqueue(entry);
        }

        if (Volatile.Read(ref _closed) == 1 && Interlocked.CompareExchange(ref _closed, 2, 1) == 1)
        {
            DeleteFence();
        }
    }

    private sealed class Entry(string key)
    {
        public readonly Lock Gate = new();
        public readonly string Key = key;
        public long LastSeq;
        public long MaxHlc;
        public long RestoreEpoch;
        public long Generation;
        public bool Cold;
        public bool Removed;
        public Dictionary<string, long>? Cursors;
        public int Dirty;

        public ChangeIndexRow ToRow(bool includeCursors) => new(Key, Generation, LastSeq, MaxHlc, RestoreEpoch, Cold)
        {
            Cursors = includeCursors && Cursors is { Count: > 0 } cursors ? new Dictionary<string, long>(cursors, StringComparer.Ordinal) : null,
        };
    }
}
