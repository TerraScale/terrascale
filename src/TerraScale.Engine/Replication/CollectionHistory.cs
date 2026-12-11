using System.Runtime.CompilerServices;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal readonly record struct CollectionHistory(
    CollectionEpoch BaseCreate,
    CollectionEpoch MarkedDrop,
    CollectionEpoch UnmarkedDrop,
    CollectionEpoch DemotedDrop)
{
    public CollectionEpoch EpochDrop => MarkedDrop.CompareTo(BaseCreate) >= 0 ? MarkedDrop : CollectionEpoch.None;

    public CollectionEpoch EpochlessDrop => Later(UnmarkedDrop, DemotedDrop);

    public CollectionEpoch AnyDrop => Later(MarkedDrop, UnmarkedDrop);

    public bool CreatedAfter(OpLogEntry entry) => BaseCreate.CompareTo(new CollectionEpoch(entry.Hlc, entry.OriginNode)) > 0;

    private static CollectionEpoch Later(CollectionEpoch left, CollectionEpoch right) => left.CompareTo(right) >= 0 ? left : right;
}

internal readonly union CollectionHistoryOutcome(CollectionHistory, StorageFailure);

internal readonly union EpochFloorOutcome(long, StorageFailure);

internal sealed class CollectionHistoryCache
{
    private readonly Lock _gate = new();

    private volatile Snapshot _snapshot = Snapshot.Empty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CollectionHistory? Find(string collection) =>
        _snapshot.TryGetHistory(collection, out var history) ? history : null;

    public void Store(string collection, CollectionHistory history)
    {
        lock (_gate)
        {
            var prev = _snapshot;
            if (prev.Histories.TryGetValue(collection, out var existing) && existing == history)
            {
                return;
            }

            var next = new Dictionary<string, CollectionHistory>(prev.Histories, StringComparer.Ordinal)
            {
                [collection] = history,
            };
            _snapshot = new Snapshot(next, collection, history, prev.TombstoneVersion, prev.Tombstone);
        }
    }

    public void Forget(string collection)
    {
        lock (_gate)
        {
            var prev = _snapshot;
            if (!prev.Histories.ContainsKey(collection))
            {
                return;
            }

            var next = new Dictionary<string, CollectionHistory>(prev.Histories, StringComparer.Ordinal);
            next.Remove(collection);
            var keepLast = prev.LastKey is not null && !string.Equals(prev.LastKey, collection, StringComparison.Ordinal);
            _snapshot = new Snapshot(
                next,
                keepLast ? prev.LastKey : null,
                keepLast ? prev.LastHistory : default,
                prev.TombstoneVersion,
                prev.Tombstone);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CollectionEpoch? FindTombstone(long version)
    {
        var snap = _snapshot;
        return snap.TombstoneVersion == version ? snap.Tombstone : null;
    }

    public void StoreTombstone(long version, CollectionEpoch tombstone)
    {
        lock (_gate)
        {
            var prev = _snapshot;
            if (prev.TombstoneVersion == version && prev.Tombstone == tombstone)
            {
                return;
            }

            _snapshot = new Snapshot(prev.Histories, prev.LastKey, prev.LastHistory, version, tombstone);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetLocalEpoch(string collection, long tombstoneVersion, out CollectionEpoch epoch)
    {
        var snap = _snapshot;
        if (snap.TombstoneVersion == tombstoneVersion && snap.TryGetHistory(collection, out var read))
        {
            var deleted = snap.Tombstone;
            var epochDrop = read.EpochDrop;
            epoch = epochDrop.CompareTo(deleted) >= 0 ? epochDrop : deleted;
            return true;
        }

        epoch = default;
        return false;
    }

    private sealed class Snapshot(
        Dictionary<string, CollectionHistory> histories,
        string? lastKey,
        CollectionHistory lastHistory,
        long tombstoneVersion,
        CollectionEpoch tombstone)
    {
        public static readonly Snapshot Empty = new(new Dictionary<string, CollectionHistory>(0, StringComparer.Ordinal), null, default, -1, default);

        public Dictionary<string, CollectionHistory> Histories { get; } = histories;

        public string? LastKey { get; } = lastKey;

        public CollectionHistory LastHistory { get; } = lastHistory;

        public long TombstoneVersion { get; } = tombstoneVersion;

        public CollectionEpoch Tombstone { get; } = tombstone;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetHistory(string collection, out CollectionHistory history)
        {
            if (LastKey is not null && ReferenceEquals(collection, LastKey))
            {
                history = LastHistory;
                return true;
            }

            return Histories.TryGetValue(collection, out history);
        }
    }
}
