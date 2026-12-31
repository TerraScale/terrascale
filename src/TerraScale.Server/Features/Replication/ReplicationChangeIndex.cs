using System.Collections.Concurrent;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed record ChangeIndexMark(string Incarnation, long Generation, bool Ready);

public sealed record ChangeIndexRow(string DatabaseKey, long Generation, long LastSeq, long MaxHlc, long RestoreEpoch, bool Cold)
{
    public IReadOnlyDictionary<string, long>? Cursors { get; init; }

    public IReadOnlyDictionary<string, long>? Origins { get; init; }

    public long CursorFor(string node) => Cursors is { } cursors && cursors.TryGetValue(node, out var seq) ? seq : -1;

    public long? ForeignHighWater(string self)
    {
        if (Origins is not { } origins)
        {
            return null;
        }

        var highest = 0L;
        var foreign = 0L;
        foreach (var (origin, seq) in origins)
        {
            highest = Math.Max(highest, seq);
            if (!string.Equals(origin, self, StringComparison.Ordinal))
            {
                foreign = Math.Max(foreign, seq);
            }
        }

        return highest >= LastSeq ? foreign : null;
    }
}

public sealed record ChangeIndexPage(string Node, string Incarnation, long Generation, IReadOnlyList<ChangeIndexRow> Rows, bool More)
{
    public bool Certain { get; init; }

    public bool LostData { get; init; }

    public bool Ready { get; init; }
}

public sealed record ChangeIndexPeer(string Node, string Region, string Url, string Incarnation, long Mark, DateTimeOffset? DepartedAt)
{
    public PeerDescriptor Descriptor => new(Node, Region, Url);
}

public readonly record struct ChangeIndexView(bool Held, bool Cold, string[] Behind);

public sealed partial class ReplicationChangeIndex : IDisposable
{
    private readonly ConcurrentDictionary<string, Entry> _rows = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Entry> _dirty = new();
    private readonly ConcurrentDictionary<string, byte> _behindKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _behindPerNode = new(StringComparer.Ordinal);
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, ChangeIndexPeer> _peers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtyPeers = new(StringComparer.Ordinal);
    private Action<string>? _behindCleared;
    private long _changes;
    private int _ready;
    private int _fenceHeld;
    private int _closed;

    public string Incarnation { get; private set; } = string.Empty;

    public bool NeedsRecovery { get; private set; }

    public bool Ready => Volatile.Read(ref _ready) == 1;

    public long DurableGeneration => Interlocked.Read(ref _durableGeneration);

    public ChangeIndexMark Mark => new(Incarnation, DurableGeneration, Ready);

    public long Changes => Interlocked.Read(ref _changes);

    public int BehindCount => _behindKeys.Count;

    public ICollection<string> BehindKeys => _behindKeys.Keys;

    public void MarkReady() => Volatile.Write(ref _ready, 1);

    public void HoldFence() => Volatile.Write(ref _fenceHeld, 1);

    public void ReleaseFence() => Volatile.Write(ref _fenceHeld, 0);

    public ChangeIndexView Peek(string databaseKey) =>
        _rows.TryGetValue(databaseKey, out var entry)
            ? new ChangeIndexView(entry.Held, entry.Cold, Volatile.Read(ref entry.Behind))
            : new ChangeIndexView(false, false, []);

    public void NoteChange(string databaseKey, IReadOnlyList<OpLogEntry> entries)
    {
        var entry = _rows.GetOrAdd(databaseKey, static key => new Entry(key));
        int? wanted;
        lock (entry.Gate)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                entry.LastSeq = Math.Max(entry.LastSeq, entries[i].Seq);
                entry.MaxHlc = Math.Max(entry.MaxHlc, entries[i].Hlc);
            }

            wanted = NoteOrigins(entry, entries);
            entry.ChangedAt = Interlocked.Increment(ref _changes);
            entry.Cold = false;
            entry.Held = true;
            entry.Removed = false;
        }

        MarkDirty(entry);
        RequestOrigins(databaseKey, wanted);
    }

    public void NoteState(
        string databaseKey,
        long lastSeq,
        long maxHlc,
        long restoreEpoch,
        IReadOnlyList<PeerCursor>? cursors,
        IReadOnlyDictionary<string, long>? origins,
        bool cold,
        long readAt)
    {
        var entry = _rows.GetOrAdd(databaseKey, static key => new Entry(key));
        int? wanted;
        lock (entry.Gate)
        {
            if (entry.ReplacedAt > readAt)
            {
                return;
            }

            if (entry.ChangedAt > readAt)
            {
                cold = false;
                if (entry.RestoreEpoch == restoreEpoch)
                {
                    lastSeq = Math.Max(lastSeq, entry.LastSeq);
                    maxHlc = Math.Max(maxHlc, entry.MaxHlc);
                }
            }

            var sameCursors = entry.RereadAt > readAt || SameCursors(entry.Cursors, cursors);
            var sameOrigins = AdoptOrigins(entry, cold ? null : origins, cold || entry.RestoreEpoch != restoreEpoch || entry.Removed);
            if (entry.Held && !entry.Removed && entry.LastSeq == lastSeq && entry.MaxHlc == maxHlc
                && entry.RestoreEpoch == restoreEpoch && entry.Cold == cold && sameCursors && sameOrigins)
            {
                return;
            }

            entry.LastSeq = lastSeq;
            entry.MaxHlc = maxHlc;
            entry.RestoreEpoch = restoreEpoch;
            entry.Cold = cold;
            entry.Held = true;
            entry.Removed = false;
            if (!sameCursors)
            {
                entry.Cursors = ToCursors(cursors);
            }

            wanted = RecheckOrigins(entry);
        }

        MarkDirty(entry);
        RequestOrigins(databaseKey, wanted);
    }

    public void NoteCursor(string databaseKey, string node, long seq)
    {
        if (seq < 0 || !_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            if (!entry.Held || entry.Removed || (entry.Cursors is { } known && known.TryGetValue(node, out var current) && current >= seq))
            {
                return;
            }

            entry.Cursors ??= new Dictionary<string, long>(StringComparer.Ordinal);
            entry.Cursors[node] = seq;
        }

        MarkDirty(entry);
    }

    public void NoteReread(string databaseKey, string node)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            entry.RereadAt = Interlocked.Increment(ref _changes);
            if (entry.Cursors?.Remove(node) != true)
            {
                return;
            }
        }

        MarkDirty(entry);
    }

    public void NoteRestored(string databaseKey, long restoreEpoch, long lastSeq)
    {
        var entry = _rows.GetOrAdd(databaseKey, static key => new Entry(key));
        int wanted;
        lock (entry.Gate)
        {
            entry.RestoreEpoch = restoreEpoch;
            entry.LastSeq = lastSeq;
            entry.Cold = false;
            entry.Held = true;
            entry.Removed = false;
            entry.Cursors = null;
            wanted = ForgetOrigins(entry);
            entry.OriginsRequested = true;
            entry.ReplacedAt = Interlocked.Increment(ref _changes);
        }

        MarkDirty(entry);
        RequestOrigins(databaseKey, wanted);
    }

    public void NoteResidency(string databaseKey, bool cold)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            if (entry.Cold == cold || !entry.Held || entry.Removed)
            {
                return;
            }

            entry.Cold = cold;
        }

        MarkDirty(entry);
    }

    public void NoteCreated(string databaseKey)
    {
        NoteChange(databaseKey, []);
        if (_rows.TryGetValue(databaseKey, out var entry))
        {
            Volatile.Write(ref entry.CreatedAt, Interlocked.Increment(ref _changes));
        }
    }

    public bool CreatedSince(string databaseKey, long readAt) =>
        _rows.TryGetValue(databaseKey, out var entry) && Volatile.Read(ref entry.CreatedAt) > readAt;

    public void Remove(string databaseKey) => Remove(databaseKey, long.MaxValue);

    public void Remove(string databaseKey, long readAt)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return;
        }

        lock (entry.Gate)
        {
            if (entry.ChangedAt > readAt)
            {
                return;
            }

            entry.LastSeq = 0;
            entry.MaxHlc = 0;
            entry.RestoreEpoch = 0;
            entry.Cold = false;
            entry.Held = false;
            entry.Cursors = null;
            entry.Removed = true;
            ForgetOrigins(entry);
            SetBehindLocked(entry, []);
            entry.ReplacedAt = Interlocked.Increment(ref _changes);
        }

        MarkDirty(entry);
    }

    public int RemoveUnheld(HashSet<string> held, long atOrBelowGeneration, Func<string, bool> stillExists)
    {
        var removed = 0;
        foreach (var (databaseKey, entry) in _rows)
        {
            bool stale;
            lock (entry.Gate)
            {
                stale = entry.Held && !entry.Removed && entry.Generation > 0 && entry.Generation <= atOrBelowGeneration
                    && Volatile.Read(ref entry.Dirty) == 0 && !held.Contains(databaseKey);
            }

            if (stale && !stillExists(databaseKey))
            {
                Remove(databaseKey);
                removed++;
            }
        }

        return removed;
    }

    public ChangeIndexRow? Get(string databaseKey)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry))
        {
            return null;
        }

        lock (entry.Gate)
        {
            return entry.Held && !entry.Removed ? entry.ToRow() : null;
        }
    }

    public List<ChangeIndexRow> HeldRows()
    {
        var rows = new List<ChangeIndexRow>();
        foreach (var (_, entry) in _rows)
        {
            lock (entry.Gate)
            {
                if (entry.Held && !entry.Removed)
                {
                    rows.Add(entry.ToRow());
                }
            }
        }

        return rows;
    }

    public bool AddBehind(string databaseKey, string node)
    {
        var entry = _rows.GetOrAdd(databaseKey, static key => new Entry(key));
        lock (entry.Gate)
        {
            var behind = entry.Behind;
            if (Array.IndexOf(behind, node) >= 0)
            {
                return false;
            }

            entry.Removed = false;
            SetBehindLocked(entry, [.. behind, node]);
        }

        MarkDirty(entry);
        return true;
    }

    public void RemoveBehind(string databaseKey, string node)
    {
        if (!_rows.TryGetValue(databaseKey, out var entry) || Array.IndexOf(Volatile.Read(ref entry.Behind), node) < 0)
        {
            return;
        }

        lock (entry.Gate)
        {
            var behind = entry.Behind;
            if (Array.IndexOf(behind, node) < 0)
            {
                return;
            }

            SetBehindLocked(entry, Array.FindAll(behind, other => !string.Equals(other, node, StringComparison.Ordinal)));
        }

        MarkDirty(entry);
    }

    public bool IsBehind(string databaseKey, string node) =>
        _rows.TryGetValue(databaseKey, out var entry) && Array.IndexOf(Volatile.Read(ref entry.Behind), node) >= 0;

    public int BehindCountFor(string node) => _behindPerNode.TryGetValue(node, out var count) ? count : 0;

    public int CountHeldOrBehind()
    {
        var count = 0;
        foreach (var (_, entry) in _rows)
        {
            if (Volatile.Read(ref entry.Behind).Length > 0 || (entry.Held && !entry.Removed))
            {
                count++;
            }
        }

        return count;
    }

    public void OnBehindCleared(Action<string> listener) => Volatile.Write(ref _behindCleared, listener);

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

    public void ResetPeerMarks()
    {
        lock (_stateLock)
        {
            foreach (var node in _peers.Keys.ToArray())
            {
                _peers[node] = _peers[node] with { Mark = 0 };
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
        }

        foreach (var databaseKey in _behindKeys.Keys)
        {
            RemoveBehind(databaseKey, node);
        }
    }

    private void SetBehindLocked(Entry entry, string[] next)
    {
        var previous = entry.Behind;
        for (var i = 0; i < previous.Length; i++)
        {
            if (Array.IndexOf(next, previous[i]) < 0)
            {
                _behindPerNode.AddOrUpdate(previous[i], 0, static (_, count) => Math.Max(0, count - 1));
            }
        }

        for (var i = 0; i < next.Length; i++)
        {
            if (Array.IndexOf(previous, next[i]) < 0)
            {
                _behindPerNode.AddOrUpdate(next[i], 1, static (_, count) => count + 1);
            }
        }

        Volatile.Write(ref entry.Behind, next);
        if (next.Length > 0)
        {
            _behindKeys.TryAdd(entry.Key, 0);
        }
        else if (_behindKeys.TryRemove(entry.Key, out _))
        {
            Volatile.Read(ref _behindCleared)?.Invoke(entry.Key);
        }
    }

    private static bool SameCursors(Dictionary<string, long>? current, IReadOnlyList<PeerCursor>? next)
    {
        var count = next?.Count ?? 0;
        if ((current?.Count ?? 0) != count)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!current!.TryGetValue(next![i].PeerNode, out var seq) || seq != next[i].LastSeq)
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, long>? ToCursors(IReadOnlyList<PeerCursor>? cursors)
    {
        if (cursors is not { Count: > 0 })
        {
            return null;
        }

        var map = new Dictionary<string, long>(cursors.Count, StringComparer.Ordinal);
        for (var i = 0; i < cursors.Count; i++)
        {
            map[cursors[i].PeerNode] = cursors[i].LastSeq;
        }

        return map;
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
            LogLateChange(_logger, entry.Key);
        }
    }

    [LoggerMessage(EventId = 7106, Level = LogLevel.Warning, Message = "Database {DatabaseKey} changed after replication closed: other servers get the change after the next start of this one")]
    private static partial void LogLateChange(ILogger logger, string databaseKey);

    private sealed class Entry(string key)
    {
        public readonly Lock Gate = new();
        public readonly string Key = key;
        public long LastSeq;
        public long MaxHlc;
        public long RestoreEpoch;
        public long Generation;
        public long ChangedAt;
        public long ReplacedAt;
        public long RereadAt;
        public long CreatedAt;
        public bool Cold;
        public bool Held;
        public bool Removed;
        public Dictionary<string, long>? Cursors;
        public Dictionary<string, long>? Origins;
        public Dictionary<string, long>? PendingOrigins;
        public int OriginsVersion;
        public bool OriginsRequested;
        public string[] Behind = [];
        public int Dirty;

        public ChangeIndexRow ToRow() => new(Key, Generation, LastSeq, MaxHlc, RestoreEpoch, Cold)
        {
            Cursors = Cursors is { Count: > 0 } cursors ? new Dictionary<string, long>(cursors, StringComparer.Ordinal) : null,
            Origins = Origins is { } origins && CoversThrough(origins, LastSeq) ? new Dictionary<string, long>(origins, StringComparer.Ordinal) : null,
        };
    }
}
