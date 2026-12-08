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

    private readonly Dictionary<string, CollectionHistory> _histories = new(StringComparer.Ordinal);

    private long _tombstoneVersion = -1;

    private CollectionEpoch _tombstone;

    public CollectionHistory? Find(string collection)
    {
        lock (_gate)
        {
            return _histories.TryGetValue(collection, out var history) ? history : null;
        }
    }

    public void Store(string collection, CollectionHistory history)
    {
        lock (_gate)
        {
            _histories[collection] = history;
        }
    }

    public void Forget(string collection)
    {
        lock (_gate)
        {
            _histories.Remove(collection);
        }
    }

    public CollectionEpoch? FindTombstone(long version)
    {
        lock (_gate)
        {
            return _tombstoneVersion == version ? _tombstone : null;
        }
    }

    public void StoreTombstone(long version, CollectionEpoch tombstone)
    {
        lock (_gate)
        {
            _tombstoneVersion = version;
            _tombstone = tombstone;
        }
    }
}
