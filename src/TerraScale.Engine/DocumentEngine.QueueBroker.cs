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
    private delegate TOutcome QueueBrokerActionDelegate<TOutcome>(in QueueStore store, List<PendingOp>? pending, out bool mutated);

    public ValueTask<QueueOutboxOutcome> PrepareQueueOutboxAsync(
        string databaseKey,
        string queue,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<QueueOutboxOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database."));
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<QueueOutboxOutcome>(cancellationToken);
        }
        if (TryRunPrepareOutboxReadOnlyFast(databaseKey, queue, limit, cancellationToken, out var readOutcome))
        {
            return ValueTask.FromResult(readOutcome);
        }
        return RunQueueBrokerWriteAsync<QueueOutboxOutcome>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? pending, out bool mutated) => store.PrepareOutbox(queue, limit, pending, out mutated),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            recordOpLog: true,
            cancellationToken);
    }

    private bool TryRunPrepareOutboxReadOnlyFast(
        string databaseKey,
        string queue,
        int limit,
        CancellationToken cancellationToken,
        out QueueOutboxOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }
        if (!slot.TryAcquireRawSlot()) { slot.ExitReader(); outcome = default; return false; }
        if (!slot.TryPopRawLive(out var entry) && !SqliteAdapter.TryOpenHotRawLive(slot.Path, slot.SchemaVersion, out entry))
        {
            slot.ReleaseRawSlot();
            slot.ExitReader();
            outcome = default;
            return false;
        }

        using var rawLease = new FastRawLease(slot, entry);
        var deadline = BeginFastDeadline(rawLease.Handle, rawLease.State, SqliteAdapter.ReadCommandTimeout, cancellationToken);
        var txStarted = false;
        try
        {
            if (!TryBeginDeferredRaw(rawLease.Handle, rawLease.State, out var txFail))
            {
                outcome = txFail;
                return true;
            }
            txStarted = true;
            var store = new QueueStore(rawLease.Handle, rawLease.State, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            return store.TryPrepareOutboxReadOnly(queue, limit, out outcome);
        }
        catch (SqliteException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var primary = ex.SqliteErrorCode & 0xFF;
            outcome = primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? StorageFailure.Busy(ex.Message) : new StorageFailure(ex.Message);
            return true;
        }
        finally
        {
            if (txStarted) { SqliteRaw.RollbackQuietlyRaw(rawLease.Handle, rawLease.State); }
            if (deadline) { EndFastDeadline(rawLease.State); }
        }
    }

    public ValueTask<QueueBrokerAckOutcome> MarkQueueOutboxHandedOffAsync(
        string databaseKey,
        string queue,
        IReadOnlyList<QueueOutboxAck> acks,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<QueueBrokerAckOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database."));
        }
        if (acks.Count == 0)
        {
            return ValueTask.FromResult<QueueBrokerAckOutcome>(new QueueBrokerAcked(0));
        }
        return RunQueueBrokerWriteAsync<QueueBrokerAckOutcome>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? _, out bool mutated) => store.MarkOutboxHandedOff(queue, acks, out mutated),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            recordOpLog: false,
            cancellationToken);
    }

    public ValueTask<QueueBrokerClaimOutcome> ClaimQueueBrokerMessagesAsync(
        string databaseKey,
        string queue,
        IReadOnlyList<QueueBrokerCandidate> candidates,
        int? visibilitySeconds,
        bool rawBodyOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<QueueBrokerClaimOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database."));
        }
        return RunQueueBrokerWriteAsync<QueueBrokerClaimOutcome>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? pending, out bool mutated) =>
                store.ClaimBrokerMessages(queue, candidates, visibilitySeconds, pending, out mutated, rawBodyOnly),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            recordOpLog: true,
            cancellationToken);
    }

    public ValueTask<QueueBrokerSettleOutcome> SettleQueueBrokerAsync(
        string databaseKey,
        SettleQueueCommand command,
        bool hasActiveBrokerHandle,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<QueueBrokerSettleOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database."));
        }
        return RunQueueBrokerWriteAsync<QueueBrokerSettleOutcome>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? pending, out bool mutated) =>
                store.SettleBroker(command, hasActiveBrokerHandle, pending, out mutated),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            recordOpLog: true,
            cancellationToken);
    }

    public ValueTask<QueueBrokerRecoverOutcome> RecoverOrphanedQueueBrokerRowsAsync(
        string databaseKey,
        string queue,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<QueueBrokerRecoverOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database."));
        }
        return RunQueueBrokerWriteAsync<QueueBrokerRecoverOutcome>(
            databaseKey,
            (in QueueStore store, List<PendingOp>? pending, out bool mutated) =>
                store.RecoverOrphanedBrokerRows(queue, pending, out mutated),
            static outcome => outcome is StorageFailure or QueueFailure,
            static failure => failure,
            static failure => failure,
            recordOpLog: true,
            cancellationToken);
    }

    public ValueTask<QueuePendingListOutcome> ListPendingQueueOutboxAsync(
        string databaseKey,
        int limit = 64,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return ValueTask.FromResult<QueuePendingListOutcome>(new QueuePendingList([], null));
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<QueuePendingListOutcome>(cancellationToken);
        }
        if (TryRunListPendingOutboxFast(databaseKey, limit, cancellationToken, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }
        return ListPendingOutboxSlowAsync(databaseKey, limit, cancellationToken);
    }

    private bool TryRunListPendingOutboxFast(string databaseKey, int limit, CancellationToken cancellationToken, out QueuePendingListOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }
        if (!slot.TryAcquireRawSlot()) { slot.ExitReader(); outcome = default; return false; }
        if (!slot.TryPopRawLive(out var entry) && !SqliteAdapter.TryOpenHotRawLive(slot.Path, slot.SchemaVersion, out entry))
        {
            slot.ReleaseRawSlot();
            slot.ExitReader();
            outcome = default;
            return false;
        }

        using var rawLease = new FastRawLease(slot, entry);
        var deadline = BeginFastDeadline(rawLease.Handle, rawLease.State, SqliteAdapter.ReadCommandTimeout, cancellationToken);
        try
        {
            var store = new QueueStore(rawLease.Handle, rawLease.State, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            outcome = store.ListPendingOutboxQueuesReadOnly(limit);
            return true;
        }
        catch (SqliteException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var primary = ex.SqliteErrorCode & 0xFF;
            outcome = primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? StorageFailure.Busy(ex.Message) : new StorageFailure(ex.Message);
            return true;
        }
        finally
        {
            if (deadline) { EndFastDeadline(rawLease.State); }
        }
    }

    private async ValueTask<QueuePendingListOutcome> ListPendingOutboxSlowAsync(string databaseKey, int limit, CancellationToken cancellationToken)
    {
        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => RunListPendingOutboxOnScope(scope, limit, cancellationToken),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private QueuePendingListOutcome RunListPendingOutboxOnScope(HotConnectionScope scope, int limit, CancellationToken cancellationToken)
    {
        using (scope)
        {
            try
            {
                var db = SqliteRaw.GetHandle(scope.Connection);
                var rawState = SqliteAdapter.GetPooledHandleState(db);
                var store = new QueueStore(db, rawState, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
                return store.ListPendingOutboxQueuesReadOnly(limit);
            }
            catch (SqliteException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var primary = ex.SqliteErrorCode & 0xFF;
                return primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? StorageFailure.Busy(ex.Message) : new StorageFailure(ex.Message);
            }
        }
    }

    private ValueTask<TOutcome> RunQueueBrokerWriteAsync<TOutcome>(
        string databaseKey,
        QueueBrokerActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        bool recordOpLog,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<TOutcome>(cancellationToken);
        }
        if (TryRunQueueBrokerWriteFast(databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, recordOpLog, cancellationToken, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }
        return RunQueueBrokerWriteSlowAsync(databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, recordOpLog, cancellationToken);
    }

    private bool TryRunQueueBrokerWriteFast<TOutcome>(
        string databaseKey,
        QueueBrokerActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        bool recordOpLog,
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
                succeeded = TryExecuteQueueBrokerWithSlot(
                    slot, databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure,
                    recordOpLog, ref deferredCommits, cancellationToken, out outcome);
            }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryRunQueueBrokerWriteGatedRaw<TOutcome>(
        string databaseKey,
        QueueBrokerActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        bool recordOpLog,
        GateLease gate,
        CancellationToken cancellationToken,
        out TOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default!; return false; }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false;
        outcome = default!;
        try
        {
            try
            {
                succeeded = TryExecuteQueueBrokerWithSlot(
                    slot, databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure,
                    recordOpLog, ref deferredCommits, cancellationToken, out outcome);
            }
            finally { slot.ExitReader(); if (succeeded) { gate.Dispose(); } }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryExecuteQueueBrokerWithSlot<TOutcome>(
        DbLeaseSlot slot,
        string databaseKey,
        QueueBrokerActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        bool recordOpLog,
        ref DeferredCommitBuffer deferredCommits,
        CancellationToken cancellationToken,
        out TOutcome outcome)
    {
        var opLogEnabled = recordOpLog && IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, QueueOpCollection, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentDedicatedRawWriter(slot, out var writer))
        {
            outcome = default!;
            return false;
        }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused))
            {
                outcome = fromStorageFailure(refused);
                return true;
            }

            var utcNow = timeProvider.GetUtcNow();
            var nowMs = utcNow.ToUnixTimeMilliseconds();
            var store = new QueueStore(db, state, nowMs);
            var recordOps = recordOpLog && (opLogEnabled || HasLocalCommitListeners);
            var pending = recordOps ? RentQueuePendingOps() : null;
            var committed = false;

            try
            {
                var result = ExecuteQueueBrokerStore(in store, action, fromStorageFailure, fromQueueFailure, pending, out var mutated);
                if (isFailure(result) || !mutated)
                {
                    outcome = result;
                    return true;
                }

                if (!recordOps || pending!.Count == 0)
                {
                    if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
                    {
                        outcome = fromStorageFailure(new StorageFailure(
                            $"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused."));
                        return true;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    var directCommit = SqliteRaw.CommitRaw(db, state);
                    if (directCommit is int)
                    {
                        committed = true;
                        store.MarkCommitted();
                        BumpDatabaseWriteEpoch(databaseKey);
                        outcome = result;
                        return true;
                    }

                    outcome = fromStorageFailure(MapBrokerCommitFailure(directCommit));
                    return true;
                }

                Span<byte> nowBuf = stackalloc byte[28];
                var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                var commit = pending.Count == 1
                    ? CommitSingleWriteRaw(db, state, slot, databaseKey, in CollectionsMarshal.AsSpan(pending)[0], epoch, nowMs, nowUtf8, QueueCollectionUtf8, ref deferredCommits, out _, out _, cancellationToken)
                    : CommitBatchWriteRaw(db, state, slot, databaseKey, pending, epoch, null, nowMs, nowUtf8, QueueCollectionUtf8, ref deferredCommits, out _, out _, cancellationToken);
                if (commit is int)
                {
                    committed = true;
                    store.MarkCommitted();
                    outcome = result;
                    return true;
                }

                outcome = fromStorageFailure(MapBrokerCommitFailure(commit));
                return true;
            }
            finally
            {
                if (pending is not null) { ReturnQueuePendingOps(pending); }
                if (!committed)
                {
                    SqliteRaw.RollbackQuietlyRaw(db, state);
                    store.MarkRolledBack();
                }
            }
        }
    }

    private async ValueTask<TOutcome> RunQueueBrokerWriteSlowAsync<TOutcome>(
        string databaseKey,
        QueueBrokerActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        bool recordOpLog,
        CancellationToken cancellationToken)
    {
        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested
            && TryRunQueueBrokerWriteGatedRaw(databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, recordOpLog, gate, cancellationToken, out var rawOutcome))
        {
            return rawOutcome;
        }

        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => await RunQueueBrokerOnScopeAsync(
                scope, databaseKey, action, isFailure, fromStorageFailure, fromQueueFailure, recordOpLog, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => fromStorageFailure(StorageFailure.Busy(b.Detail)),
            SqliteStorageFailure f => fromStorageFailure(new StorageFailure(f.Detail)),
        };
    }

    private async ValueTask<TOutcome> RunQueueBrokerOnScopeAsync<TOutcome>(
        HotConnectionScope scope,
        string databaseKey,
        QueueBrokerActionDelegate<TOutcome> action,
        Func<TOutcome, bool> isFailure,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        bool recordOpLog,
        CancellationToken cancellationToken)
    {
        using (scope)
        {
            var conn = scope.Connection;
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var failure))
            {
                return fromStorageFailure(failure);
            }
            await using var tx = opened;
            var recordOps = recordOpLog && (IsDatabaseOpLogPersistenceEnabled(databaseKey) || HasLocalCommitListeners);
            List<PendingOp>? pending = recordOps ? [] : null;
            var store = new QueueStore(conn, tx, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            var result = ExecuteQueueBrokerStore(in store, action, fromStorageFailure, fromQueueFailure, pending, out var mutated);
            if (isFailure(result) || !mutated)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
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
                var directCommit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                if (directCommit is int)
                {
                    BumpDatabaseWriteEpoch(databaseKey);
                    return result;
                }
                return fromStorageFailure(MapBrokerCommitFailure(directCommit));
            }
            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, pending, cancellationToken).ConfigureAwait(false);
            return commit is int ? result : fromStorageFailure(MapBrokerCommitFailure(commit));
        }
    }

    private static TOutcome ExecuteQueueBrokerStore<TOutcome>(
        in QueueStore store,
        QueueBrokerActionDelegate<TOutcome> action,
        Func<StorageFailure, TOutcome> fromStorageFailure,
        Func<QueueFailure, TOutcome> fromQueueFailure,
        List<PendingOp>? pending,
        out bool mutated)
    {
        mutated = false;
        try
        {
            return action(in store, pending, out mutated);
        }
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

    private static StorageFailure MapBrokerCommitFailure(SqliteWriteOutcome commit) => commit switch
    {
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation f => new StorageFailure(f.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure s => new StorageFailure(s.Detail),
        _ => new StorageFailure("Queue commit failed."),
    };
}
