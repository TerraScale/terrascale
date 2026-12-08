using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly ConditionalWeakTable<DbLeaseSlot, CollectionHistoryCache> _collectionHistories = new();

    private sealed class LocalEpochs(CollectionHistoryCache? histories)
    {
        public CollectionHistoryCache? Histories { get; } = histories;

        public Dictionary<string, CollectionEpoch> Known { get; } = new(StringComparer.Ordinal);

        public CollectionEpoch? Tombstone { get; set; }
    }

    private CollectionHistoryCache? HistoriesFor(string databaseKey) =>
        _hot.Peek(databaseKey) is { } slot ? _collectionHistories.GetValue(slot, static _ => new CollectionHistoryCache()) : null;

    private void ForgetCollectionEpoch(string databaseKey, string collection)
    {
        if (_hot.Peek(databaseKey) is { } slot && _collectionHistories.TryGetValue(slot, out var histories))
        {
            histories.Forget(collection);
        }
    }

    private async ValueTask<CollectionEpochOutcome> LocalEpochAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        string collection,
        LocalEpochs epochs,
        CancellationToken cancellationToken)
    {
        if (epochs.Known.TryGetValue(collection, out var known))
        {
            return known;
        }

        var history = await OpLogApplier.ReadHistoryAsync(conn, tx, collection, epochs.Histories, cancellationToken).ConfigureAwait(false);
        if (history is StorageFailure historyFailure)
        {
            return historyFailure;
        }

        if (epochs.Tombstone is null)
        {
            var read = await LocalTombstoneEpochAsync(databaseKey, epochs.Histories, cancellationToken).ConfigureAwait(false);
            if (read is StorageFailure tombstoneFailure)
            {
                return tombstoneFailure;
            }

            epochs.Tombstone = read switch
            {
                CollectionEpoch found => found,
                StorageFailure => CollectionEpoch.None,
            };
        }

        var deleted = epochs.Tombstone ?? CollectionEpoch.None;
        var epoch = history switch
        {
            CollectionHistory read when read.EpochDrop.CompareTo(deleted) >= 0 => read.EpochDrop,
            CollectionHistory => deleted,
            StorageFailure => deleted,
        };
        epochs.Known[collection] = epoch;
        return epoch;
    }

    private async ValueTask<CollectionEpochOutcome> LocalTombstoneEpochAsync(string databaseKey, CollectionHistoryCache? histories, CancellationToken cancellationToken)
    {
        var version = TombstoneEpoch(databaseKey);
        if (histories?.FindTombstone(version) is { } cached)
        {
            return cached;
        }

        var read = await GetDatabaseTombstoneAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        CollectionEpochOutcome outcome = read switch
        {
            DatabaseTombstone tombstone => new CollectionEpoch(tombstone.Hlc, tombstone.OriginNode),
            DatabaseTombstoneMissing => CollectionEpoch.None,
            StorageFailure failure => failure,
        };
        if (histories is not null && outcome is CollectionEpoch epoch)
        {
            histories.StoreTombstone(version, epoch);
        }

        return outcome;
    }
}
