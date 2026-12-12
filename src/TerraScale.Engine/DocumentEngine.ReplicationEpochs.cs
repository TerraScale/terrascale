using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private sealed class LocalEpochs(CollectionHistoryCache? histories)
    {
        public CollectionHistoryCache? Histories { get; } = histories;

        public Dictionary<string, CollectionEpoch> Known { get; } = new(StringComparer.Ordinal);

        public CollectionEpoch? Tombstone { get; set; }
    }

    private CollectionHistoryCache? HistoriesFor(string databaseKey) =>
        _hot.Peek(databaseKey) is { } slot ? slot.GetOrCreateCollectionHistories() : null;

    private void ForgetCollectionEpoch(string databaseKey, string collection)
    {
        if (_hot.Peek(databaseKey) is { } slot && slot.CollectionHistories is { } histories)
        {
            histories.Forget(collection);
        }
    }

    private bool TryGetCachedLocalEpoch(DbLeaseSlot slot, string databaseKey, string collection, out CollectionEpoch epoch) =>
        slot.GetOrCreateCollectionHistories().TryGetLocalEpoch(collection, TombstoneEpoch(databaseKey), out epoch);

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

    private SqliteWriteOutcome CommitSingleWriteRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        PendingOp op,
        CollectionEpoch epoch,
        string now,
        CancellationToken cancellationToken)
    {
        if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return new SqliteStorageFailure($"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused.");
        }

        List<OpLogEntry>? entries = null;
        long maxSeq = 0;
        long maxHlc = 0;
        if (IsDatabaseOpLogPersistenceEnabled(databaseKey))
        {
            if (HasLocalCommitListeners) { entries = new List<OpLogEntry>(1); }
            var appended = OpLogWriter.AppendLocalSingleRaw(db, state, nodeId, Clock, in op, epoch, now, timeProvider, entries, out maxSeq, out maxHlc, cancellationToken);
            if (appended is not int)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                return appended;
            }
        }
        else if (HasLocalCommitListeners)
        {
            entries = [OpLogWriter.CreateTransientEntry(nodeId, Clock, in op, epoch, now, timeProvider)];
        }

        return FinalizeCommitRaw(db, state, slot, databaseKey, entries, maxSeq, maxHlc, cancellationToken);
    }

    private SqliteWriteOutcome CommitSingleWriteRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        in PendingOp op,
        CollectionEpoch epoch,
        long nowMs,
        ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> collectionUtf8,
        CancellationToken cancellationToken)
    {
        if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return new SqliteStorageFailure($"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused.");
        }

        List<OpLogEntry>? entries = null;
        long maxSeq = 0;
        long maxHlc = 0;
        if (IsDatabaseOpLogPersistenceEnabled(databaseKey))
        {
            if (HasLocalCommitListeners) { entries = new List<OpLogEntry>(1); }
            var appended = OpLogWriter.AppendLocalSingleRaw(db, state, nodeId, Clock, in op, epoch, nowMs, nowUtf8, collectionUtf8, entries, out maxSeq, out maxHlc, cancellationToken);
            if (appended is not int)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                return appended;
            }
        }
        else if (HasLocalCommitListeners)
        {
            entries = [OpLogWriter.CreateTransientEntry(nodeId, Clock, in op, epoch, Encoding.UTF8.GetString(nowUtf8), timeProvider)];
        }

        return FinalizeCommitRaw(db, state, slot, databaseKey, entries, maxSeq, maxHlc, cancellationToken);
    }

    private SqliteWriteOutcome CommitBatchWriteRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        List<PendingOp> ops,
        CollectionEpoch singleEpoch,
        IReadOnlyList<CollectionEpoch>? epochs,
        string now,
        CancellationToken cancellationToken)
    {
        if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return new SqliteStorageFailure($"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused.");
        }

        List<OpLogEntry>? entries = null;
        long maxSeq = 0;
        long maxHlc = 0;
        if (IsDatabaseOpLogPersistenceEnabled(databaseKey))
        {
            if (HasLocalCommitListeners) { entries = new List<OpLogEntry>(ops.Count); }
            var appended = OpLogWriter.AppendLocalBatchRaw(db, state, nodeId, Clock, ops, singleEpoch, epochs, now, timeProvider, entries, out maxSeq, out maxHlc, cancellationToken);
            if (appended is not int)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                return appended;
            }
        }
        else if (HasLocalCommitListeners && ops.Count > 0)
        {
            entries = OpLogWriter.CreateTransientEntries(nodeId, Clock, ops, singleEpoch, epochs, now, timeProvider);
        }

        return FinalizeCommitRaw(db, state, slot, databaseKey, entries, maxSeq, maxHlc, cancellationToken);
    }

    private SqliteWriteOutcome CommitBatchWriteRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        List<PendingOp> ops,
        CollectionEpoch singleEpoch,
        IReadOnlyList<CollectionEpoch>? epochs,
        long nowMs,
        ReadOnlySpan<byte> nowUtf8,
        ReadOnlySpan<byte> singleCollectionUtf8,
        CancellationToken cancellationToken)
    {
        if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return new SqliteStorageFailure($"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused.");
        }

        List<OpLogEntry>? entries = null;
        long maxSeq = 0;
        long maxHlc = 0;
        if (IsDatabaseOpLogPersistenceEnabled(databaseKey))
        {
            if (HasLocalCommitListeners) { entries = new List<OpLogEntry>(ops.Count); }
            var appended = OpLogWriter.AppendLocalBatchRaw(db, state, nodeId, Clock, ops, singleEpoch, epochs, nowMs, nowUtf8, singleCollectionUtf8, entries, out maxSeq, out maxHlc, cancellationToken);
            if (appended is not int)
            {
                SqliteRaw.RollbackQuietlyRaw(db, state);
                return appended;
            }
        }
        else if (HasLocalCommitListeners && ops.Count > 0)
        {
            entries = OpLogWriter.CreateTransientEntries(nodeId, Clock, ops, singleEpoch, epochs, Encoding.UTF8.GetString(nowUtf8), timeProvider);
        }

        return FinalizeCommitRaw(db, state, slot, databaseKey, entries, maxSeq, maxHlc, cancellationToken);
    }

    private SqliteWriteOutcome FinalizeCommitRaw(
        sqlite3 db,
        RawHandleState? state,
        DbLeaseSlot slot,
        string databaseKey,
        List<OpLogEntry>? entries,
        long maxSeq,
        long maxHlc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var commit = SqliteRaw.CommitRaw(db, state);
        if (commit is not int rows)
        {
            SqliteRaw.RollbackQuietlyRaw(db, state);
            return commit;
        }

        if (maxSeq > 0) { slot.UpdateOriginWatermark(nodeId, maxSeq, maxHlc); }
        return entries is { Count: > 0 } ? RaiseLocalCommit(databaseKey, entries, rows, slot.RestoreEpoch) : rows;
    }
}
