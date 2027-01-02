using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private delegate TOutcome QueueActionDelegate<TOutcome>(in QueueStore store, List<PendingOp>? pending, out bool mutated);

    public ValueTask<QueueReceiveBatchResult> ReceiveQueueBatchAsync(
        string databaseKey,
        string queue,
        IReadOnlyList<ReceiveQueueBatchItem> items,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return ValueTask.FromResult<QueueReceiveBatchResult>(new QueueFailure(403, "protected_database", "Queues require an application database.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueueReceiveBatchResult>(cancellationToken); }
        return RunQueueActionAsync<QueueReceiveBatchResult>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? pending, out bool mutated) => store.ReceiveBatch(queue, items, pending, out mutated),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            cancellationToken);
    }

    public ValueTask<QueueAckBatchResult> AckQueueBatchAsync(
        string databaseKey,
        string queue,
        IReadOnlyList<AckQueueBatchItem> items,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return ValueTask.FromResult<QueueAckBatchResult>(new QueueFailure(403, "protected_database", "Queues require an application database.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueueAckBatchResult>(cancellationToken); }
        return RunQueueActionAsync<QueueAckBatchResult>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? pending, out bool mutated) => store.AckBatch(queue, items, pending, out mutated),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            cancellationToken);
    }

    public ValueTask<QueueExchangeResult> ExchangeQueueAsync(
        string databaseKey,
        IReadOnlyList<AckQueueBatchItem> items,
        ReceiveQueueCommand receive,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return ValueTask.FromResult<QueueExchangeResult>(new QueueFailure(403, "protected_database", "Queues require an application database.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueueExchangeResult>(cancellationToken); }
        return RunQueueActionAsync<QueueExchangeResult>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? pending, out bool mutated) => store.Exchange(items, receive, pending, out mutated),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            cancellationToken);
    }

    public ValueTask<QueueNamesPageOutcome> ListQueueNamesAsync(
        string databaseKey,
        int limit = 100,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return ValueTask.FromResult<QueueNamesPageOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueueNamesPageOutcome>(cancellationToken); }
        if (TryRunQueueReadFast(databaseKey, (in QueueStore store) => store.ListQueueNames(limit, cursor), cancellationToken, out var fast))
        {
            return ValueTask.FromResult(fast);
        }
        return RunQueueReadSlowAsync(databaseKey, (in QueueStore store) => store.ListQueueNames(limit, cursor), static f => f, cancellationToken);
    }

    public ValueTask<QueueStatsSampleOutcome> GetQueueStatsSampleAsync(
        string databaseKey,
        string queue,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return ValueTask.FromResult<QueueStatsSampleOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueueStatsSampleOutcome>(cancellationToken); }
        if (TryRunQueueReadFast(databaseKey, (in QueueStore store) => store.GetStatsSample(queue), cancellationToken, out var fast))
        {
            return ValueTask.FromResult(fast);
        }
        return RunQueueReadSlowAsync(databaseKey, (in QueueStore store) => store.GetStatsSample(queue), static f => f, cancellationToken);
    }

    private delegate TOutcome QueueReadDelegate<TOutcome>(in QueueStore store);

    private bool TryRunQueueReadFast<TOutcome>(
        string databaseKey,
        QueueReadDelegate<TOutcome> read,
        CancellationToken cancellationToken,
        out TOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default!; return false; }
        if (!slot.TryAcquireRawSlot()) { slot.ExitReader(); outcome = default!; return false; }
        if (!slot.TryPopRawLive(out var entry) && !(slot.WakesUp() && SqliteAdapter.TryOpenHotRawLive(slot.Path, slot.SchemaVersion, out entry)))
        {
            slot.ReleaseRawSlot();
            slot.ExitReader();
            outcome = default!;
            return false;
        }
        using var rawLease = new FastRawLease(slot, entry);
        var deadline = BeginFastDeadline(rawLease.Handle, rawLease.State, SqliteAdapter.ReadCommandTimeout, cancellationToken);
        try
        {
            var store = new QueueStore(rawLease.Handle, rawLease.State, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
            outcome = read(in store);
            return true;
        }
        catch (SqliteException)
        {
            outcome = default!;
            return false;
        }
        finally
        {
            if (deadline) { EndFastDeadline(rawLease.State); }
        }
    }

    private async ValueTask<TOutcome> RunQueueReadSlowAsync<TOutcome>(
        string databaseKey,
        QueueReadDelegate<TOutcome> read,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        CancellationToken cancellationToken)
    {
        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => ExecuteQueueReadScope(scope, read, fromStorageFailure, cancellationToken),
            SqliteBusy b => fromStorageFailure(StorageFailure.Busy(b.Detail)),
            SqliteStorageFailure f => fromStorageFailure(new StorageFailure(f.Detail)),
        };
    }

    private TOutcome ExecuteQueueReadScope<TOutcome>(
        HotConnectionScope scope,
        QueueReadDelegate<TOutcome> read,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        CancellationToken cancellationToken)
    {
        using (scope)
        {
            try
            {
                var db = SqliteRaw.GetHandle(scope.Connection);
                var state = SqliteAdapter.GetPooledHandleState(db);
                var store = new QueueStore(db, state, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
                return read(in store);
            }
            catch (SqliteException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var primary = ex.SqliteErrorCode & 0xFF;
                return fromStorageFailure(primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? StorageFailure.Busy(ex.Message) : new StorageFailure(ex.Message));
            }
        }
    }

    private ValueTask<TOutcome> RunQueueActionAsync<TOutcome>(
        string databaseKey,
        QueueActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        CancellationToken cancellationToken)
    {
        if (TryRunQueueActionFast(databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, cancellationToken, out var fast))
        {
            return ValueTask.FromResult(fast);
        }
        return RunInQueueLaneAsync(databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, cancellationToken);
    }

    private bool TryRunQueueActionFast<TOutcome>(
        string databaseKey,
        QueueActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        CancellationToken cancellationToken,
        out TOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default!; return false; }
        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        {
            slot.ExitReader();
            outcome = default!;
            return false;
        }
        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false;
        outcome = default!;
        try
        {
            try
            {
                succeeded = TryExecuteQueueActionWithSlot(slot, databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, ref deferredCommits, cancellationToken, out outcome);
            }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryExecuteQueueActionWithSlot<TOutcome>(
        DbLeaseSlot slot,
        string databaseKey,
        QueueActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        ref DeferredCommitBuffer deferredCommits,
        CancellationToken cancellationToken,
        out TOutcome outcome)
    {
        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, QueueOpCollection, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentLocalRawWriter(slot, databaseKey, out var writer))
        {
            outcome = default!;
            return false;
        }
        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = fromStorageFailure(refused); return true; }
            var utcNow = timeProvider.GetUtcNow();
            var nowMs = utcNow.ToUnixTimeMilliseconds();
            var store = new QueueStore(db, state, nowMs, CompactStorageEnabled);
            var recordOps = opLogEnabled || HasLocalCommitListeners;
            var pending = recordOps ? RentQueuePendingOps() : null;
            var committed = false;
            try
            {
                var result = ExecuteQueueActionStore(in store, action, fromStorageFailure, fromQueueFailure, pending, out var mutated);
                if (isFailure(result) || !mutated) { outcome = result; return true; }
                if (!recordOps || pending!.Count == 0)
                {
                    if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
                    {
                        outcome = fromStorageFailure(new StorageFailure(
                            $"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused."));
                        return true;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsQueueCommitAllowed(databaseKey))
                    {
                        outcome = fromStorageFailure(StorageFailure.Busy(QueueOwnerUnavailableDetail));
                        return true;
                    }
                    var directCommit = SqliteRaw.CommitRaw(db, state);
                    if (directCommit is int) { committed = true; store.MarkCommitted(); BumpDatabaseWriteEpoch(databaseKey); outcome = result; return true; }
                    outcome = fromStorageFailure(MapQueueActionCommitFailure(directCommit));
                    return true;
                }
                Span<byte> nowBuf = stackalloc byte[28];
                var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                var commit = pending.Count == 1
                    ? CommitSingleWriteRaw(db, state, slot, databaseKey, in CollectionsMarshal.AsSpan(pending)[0], epoch, nowMs, nowUtf8, QueueCollectionUtf8, ref deferredCommits, out _, out _, cancellationToken, checkQueueLease: true)
                    : CommitBatchWriteRaw(db, state, slot, databaseKey, pending, epoch, null, nowMs, nowUtf8, QueueCollectionUtf8, ref deferredCommits, out _, out _, cancellationToken, checkQueueLease: true);
                if (commit is int) { committed = true; store.MarkCommitted(); outcome = result; return true; }
                outcome = fromStorageFailure(MapQueueActionCommitFailure(commit));
                return true;
            }
            finally
            {
                if (pending is not null) { ReturnQueuePendingOps(pending); }
                if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); if (store.MarkRolledBack()) { KeepQueueSchema(db, state, databaseKey); } }
            }
        }
    }

    private async ValueTask<TOutcome> RunQueueActionSlowAsync<TOutcome>(
        string databaseKey,
        QueueActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        CancellationToken cancellationToken)
    {
        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is not null)
        {
            var deferredCommits = default(DeferredCommitBuffer);
            var succeeded = false;
            TOutcome rawOutcome = default!;
            try
            {
                try { succeeded = TryExecuteQueueActionWithSlot(slot, databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, ref deferredCommits, cancellationToken, out rawOutcome); }
                finally { slot.ExitReader(); }
            }
            finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
            if (succeeded) { return rawOutcome; }
        }

        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => await RunQueueActionScopeAsync(scope, databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => fromStorageFailure(StorageFailure.Busy(b.Detail)),
            SqliteStorageFailure f => fromStorageFailure(new StorageFailure(f.Detail)),
        };
    }

    private async ValueTask<TOutcome> RunQueueActionScopeAsync<TOutcome>(
        HotConnectionScope scope,
        string databaseKey,
        QueueActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        CancellationToken cancellationToken)
    {
        using (scope)
        {
            var conn = scope.Connection;
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var failure)) { return fromStorageFailure(failure); }
            await using var tx = opened;
            var recordOps = IsDatabaseOpLogPersistenceEnabled(databaseKey) || HasLocalCommitListeners;
            List<PendingOp>? pending = recordOps ? [] : null;
            var store = new QueueStore(conn, tx, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
            var result = ExecuteQueueActionStore(in store, action, fromStorageFailure, fromQueueFailure, pending, out var mutated);
            if (isFailure(result) || !mutated)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                KeepQueueSchema(conn, in store, databaseKey);
                return result;
            }
            if (!recordOps || pending!.Count == 0)
            {
                if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return fromStorageFailure(new StorageFailure(
                        $"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused."));
                }
                if (!IsQueueCommitAllowed(databaseKey))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return fromStorageFailure(StorageFailure.Busy(QueueOwnerUnavailableDetail));
                }
                var directCommit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                if (directCommit is int) { BumpDatabaseWriteEpoch(databaseKey); return result; }
                return fromStorageFailure(MapQueueActionCommitFailure(directCommit));
            }
            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, pending, cancellationToken).ConfigureAwait(false);
            return commit is int ? result : fromStorageFailure(MapQueueActionCommitFailure(commit));
        }
    }

    private static TOutcome ExecuteQueueActionStore<TOutcome>(
        in QueueStore store,
        QueueActionDelegate<TOutcome> action,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        List<PendingOp>? pending,
        out bool mutated)
    {
        mutated = false;
        try { return action(in store, pending, out mutated); }
        catch (SqliteException ex)
        {
            var primary = ex.SqliteErrorCode & 0xFF;
            return fromStorageFailure(primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? StorageFailure.Busy(ex.Message) : new StorageFailure(ex.Message));
        }
        catch (JsonException)
        {
            return fromQueueFailure(new QueueFailure(400, "validation_error", "The queue message cannot be represented as JSON."));
        }
    }

    private static StorageFailure MapQueueActionCommitFailure(SqliteWriteOutcome commit) => commit switch
    {
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation f => new StorageFailure(f.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure s => new StorageFailure(s.Detail),
        _ => new StorageFailure("Queue commit failed."),
    };
}
