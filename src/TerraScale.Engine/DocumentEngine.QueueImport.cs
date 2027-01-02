using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<QueueImportOutcome> ImportQueuesAsync(
        string databaseKey,
        QueueImportBatch batch,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return new QueueFailure(403, "protected_database", "Queues require an application database.");
        }

        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();

        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => await RunImportQueuesAsync(scope, databaseKey, batch, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<QueueImportOutcome> RunImportQueuesAsync(
        HotConnectionScope scope,
        string databaseKey,
        QueueImportBatch batch,
        CancellationToken cancellationToken)
    {
        using (scope)
        {
            var conn = scope.Connection;
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var failure)) { return failure; }
            await using var tx = opened;
            var recordOps = IsDatabaseOpLogPersistenceEnabled(databaseKey) || HasLocalCommitListeners;
            List<PendingOp>? pending = recordOps ? [] : null;
            QueueImportOutcome result;
            bool mutated;
            try
            {
                var store = new QueueStore(conn, tx, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
                result = store.ImportBatch(batch, pending, out mutated);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                var primary = ex.SqliteErrorCode & 0xFF;
                return primary is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED
                    ? StorageFailure.Busy(ex.Message)
                    : new StorageFailure(ex.Message);
            }

            if (result is StorageFailure or QueueFailure || !mutated)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return result;
            }

            if (!recordOps || pending!.Count == 0)
            {
                if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new StorageFailure(
                        $"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused.");
                }

                if (!IsQueueCommitAllowed(databaseKey))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return StorageFailure.Busy(QueueOwnerUnavailableDetail);
                }

                var directCommit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                if (directCommit is int)
                {
                    BumpDatabaseWriteEpoch(databaseKey);
                    return result;
                }

                return MapQueueImportCommitFailure(directCommit);
            }

            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, pending, cancellationToken).ConfigureAwait(false);
            return commit is int ? result : MapQueueImportCommitFailure(commit);
        }
    }

    private static QueueImportOutcome MapQueueImportCommitFailure(SqliteWriteOutcome commit) => commit switch
    {
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation f => new StorageFailure(f.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure s => new StorageFailure(s.Detail),
        _ => new StorageFailure("Queue import commit failed."),
    };
}
