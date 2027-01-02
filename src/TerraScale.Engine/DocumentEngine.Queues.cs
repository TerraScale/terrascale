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
    private const string QueueOpCollection = "ts_queues";
    private static ReadOnlySpan<byte> QueueCollectionUtf8 => "ts_queues"u8;

    [ThreadStatic]
    private static List<PendingOp>? _queuePendingScratch;

    private static List<PendingOp> RentQueuePendingOps()
    {
        var list = _queuePendingScratch;
        if (list is not null) { _queuePendingScratch = null; list.Clear(); return list; }
        return new List<PendingOp>(4);
    }

    private static void ReturnQueuePendingOps(List<PendingOp> list)
    {
        list.Clear();
        _queuePendingScratch = list;
    }

    private static bool IsReadOnlyQueueCommand(QueueCommand command) => command switch
    {
        ListQueues or GetQueueCommand or BrowseQueueMessagesCommand or GetQueueMessageCommand or ListTopicsCommand => true,
        ReceiveQueueCommand { WaitOnly: true } => true,
        ReceiveQueueCommand or ConfigureQueueCommand or DeleteQueueCommand or SendQueueCommand or SettleQueueCommand or ReplayQueueCommand or PurgeQueueCommand
            or PublishTopicCommand or SubscribeQueueCommand or CancelQueueMessageCommand or ReleaseQueueMessagesCommand => false,
    };

    public ValueTask<QueueOutcome> QueueAsync(string databaseKey, QueueCommand command, CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return ValueTask.FromResult<QueueOutcome>(new QueueFailure(403, "protected_database", "Queues require an application database.")); }
        if (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueueOutcome>(cancellationToken); }
        if (IsReadOnlyQueueCommand(command) && TryRunReadOnlyQueueFast(databaseKey, command, cancellationToken, out var readOutcome))
        {
            return ValueTask.FromResult(readOutcome);
        }
        if (TryRunQueueFast(databaseKey, command, cancellationToken, out var fastOutcome))
        {
            return ValueTask.FromResult(fastOutcome);
        }
        return IsReadOnlyQueueCommand(command)
            ? QueueSlowAsync(databaseKey, command, cancellationToken)
            : RunInQueueLaneAsync<QueueOutcome>(
                databaseKey,
                (in QueueStore store, List<PendingOp>? pending, out bool mutated) => store.Run(command, pending, out mutated),
                static outcome => outcome is StorageFailure or QueueFailure,
                static failure => failure,
                static failure => failure,
                cancellationToken);
    }

    private bool TryRunReadOnlyQueueFast(string databaseKey, QueueCommand command, CancellationToken cancellationToken, out QueueOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }
        if (!slot.TryAcquireRawSlot()) { slot.ExitReader(); outcome = default; return false; }
        if (!slot.TryPopRawLive(out var entry) && !(slot.WakesUp() && SqliteAdapter.TryOpenHotRawLive(slot.Path, slot.SchemaVersion, out entry)))
        {
            slot.ReleaseRawSlot();
            slot.ExitReader();
            outcome = default;
            return false;
        }

        using var rawLease = new FastRawLease(slot, entry);
        var deadline = BeginFastDeadline(rawLease.Handle, rawLease.State, SqliteAdapter.ReadCommandTimeout, cancellationToken);
        var timedOut = false;
        var txStarted = false;
        try
        {
            if (command is BrowseQueueMessagesCommand or GetQueueMessageCommand)
            {
                if (!TryBeginDeferredRaw(rawLease.Handle, rawLease.State, out var txFail))
                {
                    if (deadline) { timedOut = EndFastDeadline(rawLease.State); deadline = false; }
                    if (timedOut) { outcome = StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout); return true; }
                    cancellationToken.ThrowIfCancellationRequested();
                    outcome = txFail;
                    return true;
                }
                txStarted = true;
            }
            var store = new QueueStore(rawLease.Handle, rawLease.State, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
            var result = store.RunReadOnly(command);
            if (deadline) { timedOut = EndFastDeadline(rawLease.State); deadline = false; }
            outcome = timedOut ? StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout) : result;
            return true;
        }
        catch (SqliteException ex)
        {
            if (deadline) { timedOut = EndFastDeadline(rawLease.State); deadline = false; }
            outcome = MapReadOnlyQueueSqliteException(ex, timedOut, cancellationToken);
            return true;
        }
        catch (JsonException)
        {
            outcome = new QueueFailure(400, "validation_error", "The queue message cannot be represented as JSON.");
            return true;
        }
        finally
        {
            if (deadline) { EndFastDeadline(rawLease.State); }
            if (txStarted) { SqliteRaw.RollbackQuietlyRaw(rawLease.Handle, rawLease.State); }
        }
    }

    private static StorageFailure MapReadOnlyQueueSqliteException(SqliteException ex, bool timedOut, CancellationToken cancellationToken)
    {
        if (timedOut) { return StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout); }
        cancellationToken.ThrowIfCancellationRequested();
        var primary = ex.SqliteErrorCode & 0xFF;
        return primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED
            ? StorageFailure.Busy(ex.Message)
            : primary == raw.SQLITE_INTERRUPT
                ? StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout)
                : new StorageFailure(ex.Message);
    }

    private bool TryRunQueueFast(string databaseKey, QueueCommand command, CancellationToken cancellationToken, out QueueOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var pinnedGate = slot.PinnedGate;
        KeyedGatePool.FastGateLease fallbackGate = default;
        if (!(pinnedGate is not null ? _gates.TryEnterPinned(pinnedGate) : _gates.TryAcquireFast(databaseKey, out fallbackGate)))
        {
            slot.ExitReader();
            outcome = default;
            return false;
        }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false;
        outcome = default;
        try
        {
            try { succeeded = TryExecuteQueueWithSlot(slot, databaseKey, command, ref deferredCommits, cancellationToken, out outcome); }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryRunQueueGatedRaw(string databaseKey, QueueCommand command, GateLease gate, CancellationToken cancellationToken, out QueueOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }

        var deferredCommits = default(DeferredCommitBuffer);
        var succeeded = false;
        outcome = default;
        try
        {
            try { succeeded = TryExecuteQueueWithSlot(slot, databaseKey, command, ref deferredCommits, cancellationToken, out outcome); }
            finally { slot.ExitReader(); if (succeeded) { gate.Dispose(); } }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryExecuteQueueWithSlot(
        DbLeaseSlot slot, string databaseKey, QueueCommand command,
        ref DeferredCommitBuffer deferredCommits, CancellationToken cancellationToken, out QueueOutcome outcome)
    {
        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, QueueOpCollection, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentLocalRawWriter(slot, databaseKey, out var writer))
        {
            outcome = default;
            return false;
        }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }

            var utcNow = timeProvider.GetUtcNow();
            var nowMs = utcNow.ToUnixTimeMilliseconds();
            var store = new QueueStore(db, state, nowMs, CompactStorageEnabled);
            var recordOps = opLogEnabled || HasLocalCommitListeners;
            var pending = recordOps ? RentQueuePendingOps() : null;
            var committed = false;

            try
            {
                var result = ExecuteQueueStore(in store, command, pending, out var mutated);
                if (result is StorageFailure or QueueFailure || !mutated)
                {
                    outcome = result;
                    return true;
                }

                if (!recordOps || pending!.Count == 0)
                {
                    if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
                    {
                        outcome = StorageFailure.Busy(
                            $"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused.");
                        return true;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsQueueCommitAllowed(databaseKey))
                    {
                        outcome = StorageFailure.Busy(QueueOwnerUnavailableDetail);
                        return true;
                    }
                    var directCommit = SqliteRaw.CommitRaw(db, state);
                    if (directCommit is int)
                    {
                        committed = true;
                        store.MarkCommitted();
                        BumpDatabaseWriteEpoch(databaseKey);
                        outcome = result;
                        return true;
                    }

                    outcome = MapQueueCommitFailure(directCommit);
                    return true;
                }

                Span<byte> nowBuf = stackalloc byte[28];
                var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;
                var commit = pending.Count == 1
                    ? CommitSingleWriteRaw(db, state, slot, databaseKey, in CollectionsMarshal.AsSpan(pending)[0], epoch, nowMs, nowUtf8, QueueCollectionUtf8, ref deferredCommits, out _, out _, cancellationToken, checkQueueLease: true)
                    : CommitBatchWriteRaw(db, state, slot, databaseKey, pending, epoch, null, nowMs, nowUtf8, QueueCollectionUtf8, ref deferredCommits, out _, out _, cancellationToken, checkQueueLease: true);
                if (commit is int)
                {
                    committed = true;
                    store.MarkCommitted();
                    outcome = result;
                    return true;
                }

                outcome = MapQueueCommitFailure(commit);
                return true;
            }
            finally
            {
                if (pending is not null) { ReturnQueuePendingOps(pending); }
                if (!committed)
                {
                    SqliteRaw.RollbackQuietlyRaw(db, state);
                    if (store.MarkRolledBack()) { KeepQueueSchema(db, state, databaseKey); }
                }
            }
        }
    }

    private async ValueTask<QueueOutcome> QueueSlowAsync(string databaseKey, QueueCommand command, CancellationToken cancellationToken)
    {
        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested && TryRunQueueGatedRaw(databaseKey, command, gate, cancellationToken, out var rawOutcome))
        {
            return rawOutcome;
        }
        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => await RunQueueAsync(scope, databaseKey, command, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<QueueOutcome> RunQueueAsync(HotConnectionScope scope, string databaseKey, QueueCommand command, CancellationToken cancellationToken)
    {
        using (scope)
        {
            var conn = scope.Connection;
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var failure)) { return failure; }
            await using var tx = opened;
            var recordOps = IsDatabaseOpLogPersistenceEnabled(databaseKey) || HasLocalCommitListeners;
            List<PendingOp>? pending = recordOps ? [] : null;
            var result = ExecuteQueue(conn, tx, command, pending, out var mutated);
            if (result is StorageFailure or QueueFailure || !mutated)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                KeepQueueSchema(conn, new QueueStore(conn, tx, 0, CompactStorageEnabled), databaseKey);
                return result;
            }
            if (!recordOps || pending!.Count == 0)
            {
                if (!_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return StorageFailure.Busy(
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
                return MapQueueCommitFailure(directCommit);
            }
            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, pending, cancellationToken).ConfigureAwait(false);
            return commit is int ? result : MapQueueCommitFailure(commit);
        }
    }

    private static QueueOutcome MapQueueCommitFailure(SqliteWriteOutcome commit) => commit switch
    {
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation f => new StorageFailure(f.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure s => new StorageFailure(s.Detail),
        _ => new StorageFailure("Queue commit failed."),
    };

    private static QueueOutcome ExecuteQueueStore(in QueueStore store, QueueCommand command, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        try
        {
            return store.Run(command, pending, out mutated);
        }
        catch (SqliteException ex)
        {
            var primary = ex.SqliteErrorCode & 0xFF;
            return primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? StorageFailure.Busy(ex.Message) : new StorageFailure(ex.Message);
        }
        catch (JsonException)
        {
            return new QueueFailure(400, "validation_error", "The queue message cannot be represented as JSON.");
        }
    }

    private QueueOutcome ExecuteQueue(SqliteConnection conn, SqliteTransaction tx, QueueCommand command, List<PendingOp>? pending, out bool mutated)
    {
        var store = new QueueStore(conn, tx, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
        return ExecuteQueueStore(in store, command, pending, out mutated);
    }

    public async ValueTask<QueueOutcome> ReadNewestDeadLettersAsync(string databaseKey, string queue, int limit, CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return new QueueFailure(403, "protected_database", "Queues require an application database."); }
        if (cancellationToken.IsCancellationRequested) { return await ValueTask.FromCanceled<QueueOutcome>(cancellationToken).ConfigureAwait(false); }
        var hot = _hot.TryEnterReader(databaseKey);
        if (hot is not null && hot.TryAcquireRawSlot())
        {
            if (hot.TryPopRawLive(out var entry) || hot.WakesUp() && SqliteAdapter.TryOpenHotRawLive(hot.Path, hot.SchemaVersion, out entry))
            {
                using var rawLease = new FastRawLease(hot, entry);
                var deadline = BeginFastDeadline(rawLease.Handle, rawLease.State, SqliteAdapter.ReadCommandTimeout, cancellationToken);
                var timedOut = false;
                var txStarted = false;
                try
                {
                    if (!TryBeginDeferredRaw(rawLease.Handle, rawLease.State, out var txFail))
                    {
                        if (deadline) { timedOut = EndFastDeadline(rawLease.State); deadline = false; }
                        if (timedOut) { return StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout); }
                        cancellationToken.ThrowIfCancellationRequested();
                        return txFail;
                    }
                    txStarted = true;
                    var store = new QueueStore(rawLease.Handle, rawLease.State, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
                    var result = store.ReadNewestDeadLetters(queue, limit);
                    if (deadline) { timedOut = EndFastDeadline(rawLease.State); deadline = false; }
                    return timedOut ? StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout) : result;
                }
                catch (SqliteException ex)
                {
                    if (deadline) { timedOut = EndFastDeadline(rawLease.State); deadline = false; }
                    return MapReadOnlyQueueSqliteException(ex, timedOut, cancellationToken);
                }
                finally
                {
                    if (deadline) { EndFastDeadline(rawLease.State); }
                    if (txStarted) { SqliteRaw.RollbackQuietlyRaw(rawLease.Handle, rawLease.State); }
                }
            }
            hot.ReleaseRawSlot();
            hot.ExitReader();
        }
        else if (hot is not null)
        {
            hot.ExitReader();
        }

        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not HotConnectionScope scope)
        {
            return opened switch
            {
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                HotConnectionScope => throw new InvalidOperationException(),
            };
        }
        using (scope)
        {
            try
            {
                var db = SqliteRaw.GetHandle(scope.Connection);
                var store = new QueueStore(db, SqliteAdapter.GetPooledHandleState(db), timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
                return store.ReadNewestDeadLetters(queue, limit);
            }
            catch (SqliteException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var primary = ex.SqliteErrorCode & 0xFF;
                return primary is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? StorageFailure.Busy(ex.Message) : new StorageFailure(ex.Message);
            }
        }
    }

    public async ValueTask<(int KeysDeleted, int TombstonesDeleted)> PruneQueueMaintenanceAsync(
        string databaseKey,
        int maxBatches = 10,
        CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey) || cancellationToken.IsCancellationRequested)
        {
            return (0, 0);
        }

        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!DatabaseExists(databaseKey) || _pendingRemoteDeletes.ContainsKey(databaseKey))
        {
            return (0, 0);
        }

        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not HotConnectionScope scope)
        {
            return (0, 0);
        }

        using (scope)
        {
            var conn = scope.Connection;
            if (!SqliteAdapter.TryBeginImmediate(conn, out var tx, out _))
            {
                return (0, 0);
            }

            await using (tx)
            {
                try
                {
                    var store = new QueueStore(conn, tx, timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), CompactStorageEnabled);
                    var result = store.PruneMaintenance(maxBatches);
                    if (result.KeysDeleted == 0 && result.TombstonesDeleted == 0)
                    {
                        await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                        return result;
                    }

                    var committed = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
                    return committed is int ? result : (0, 0);
                }
                catch (SqliteException)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return (0, 0);
                }
            }
        }
    }

    private TransactionOutcome? UnwrittenOpInTransaction(SqliteConnection conn, SqliteTransaction tx, string databaseKey,
        TransactionOperation op, List<TransactionResultItem> results, List<PendingOp> pending, TransactionTrace? trace = null) =>
        op.Op switch
        {
            TransactionOpKind.Check => RecordCheck(results, op, trace),
            TransactionOpKind.Enqueue => EnqueueInTransaction(conn, tx, databaseKey, op, results, pending, trace),
            TransactionOpKind.Publish => PublishInTransaction(conn, tx, databaseKey, op, results, pending, trace),
            _ => AckInTransaction(conn, tx, databaseKey, op, results, pending, trace),
        };

    private TransactionOutcome? EnqueueInTransaction(SqliteConnection conn, SqliteTransaction tx, string databaseKey,
        TransactionOperation op, List<TransactionResultItem> results, List<PendingOp> pending, TransactionTrace? trace = null)
    {
        if (IsPlatformDatabaseKey(databaseKey) || op.Id is not null || op.Data is not { ValueKind: JsonValueKind.Object } data)
        {
            return new EngineValidationFailure("Enqueue requires an application database, a queue name in collection and a send request in data.");
        }
        QueueSend? message;
        try { message = data.Deserialize<QueueSend>(EngineJson.Options); }
        catch (JsonException) { return new EngineValidationFailure("Invalid Enqueue data."); }
        if (message is null) { return new EngineValidationFailure("Missing Enqueue data."); }
        if (op.QueueTenant is { } tenant) { message = message with { Tenant = tenant }; }
        var recordOps = IsDatabaseOpLogPersistenceEnabled(databaseKey) || HasLocalCommitListeners;
        var outcome = ExecuteQueue(conn, tx, new SendQueueCommand(op.Collection, [message]), recordOps ? pending : null, out _);
        if (outcome is QueueFailure failure) { return new EngineValidationFailure(failure.Message); }
        if (outcome is StorageFailure storage) { return storage; }
        if (outcome is not QueueSent sent) { return new StorageFailure("Missing queue receipt."); }
        if (!sent.Messages[0].Duplicate)
        {
            trace?.RecordEnqueue(op.Collection, message.HasBody ? message.BodyUtf8Span().Length : 0);
        }
        results.Add(new TransactionResultItem(op.Op, op.Collection, sent.Messages[0].Id, null));
        return null;
    }

    private TransactionOutcome? PublishInTransaction(SqliteConnection conn, SqliteTransaction tx, string databaseKey,
        TransactionOperation op, List<TransactionResultItem> results, List<PendingOp> pending, TransactionTrace? trace)
    {
        if (IsPlatformDatabaseKey(databaseKey) || op.Id is not null || op.Data is not { ValueKind: JsonValueKind.Object } data)
        {
            return new EngineValidationFailure("Publish requires an application database, a topic name in collection and a send request in data.");
        }
        QueueSend? message;
        try { message = data.Deserialize<QueueSend>(EngineJson.Options); }
        catch (JsonException) { return new EngineValidationFailure("Invalid Publish data."); }
        if (message is null) { return new EngineValidationFailure("Missing Publish data."); }
        if (op.QueueTenant is { } tenant) { message = message with { Tenant = tenant }; }
        var recordOps = IsDatabaseOpLogPersistenceEnabled(databaseKey) || HasLocalCommitListeners;
        var outcome = ExecuteQueue(conn, tx, new PublishTopicCommand(op.Collection, [message]), recordOps ? pending : null, out _);
        if (outcome is QueueFailure failure) { return new EngineValidationFailure(failure.Message); }
        if (outcome is StorageFailure storage) { return storage; }
        if (outcome is not TopicPublished { Messages: [var published] }) { return new StorageFailure("Missing topic receipt."); }
        var bytes = message.BodyUtf8Span().Length;
        foreach (var delivery in published.Queues)
        {
            if (!delivery.Duplicate) { trace?.RecordEnqueue(delivery.Queue, bytes); }
        }
        results.Add(new TransactionResultItem(op.Op, op.Collection, string.Empty, null));
        return null;
    }

    private TransactionOutcome? AckInTransaction(SqliteConnection conn, SqliteTransaction tx, string databaseKey,
        TransactionOperation op, List<TransactionResultItem> results, List<PendingOp> pending, TransactionTrace? trace = null)
    {
        if (IsPlatformDatabaseKey(databaseKey) || string.IsNullOrEmpty(op.Id) || op.Data is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("lease", out var leaseProp) || leaseProp.ValueKind != JsonValueKind.String
            || leaseProp.GetString() is not { Length: > 0 } lease)
        {
            return new EngineValidationFailure("Ack requires an application database, a queue name in collection, a message id in id and a lease in data.");
        }
        var recordOps = IsDatabaseOpLogPersistenceEnabled(databaseKey) || HasLocalCommitListeners;
        var outcome = ExecuteQueue(conn, tx, new SettleQueueCommand(op.Collection, op.Id, lease, "ack"), recordOps ? pending : null, out _);
        if (outcome is QueueFailure failure)
        {
            if (trace is not null) { trace.QueueError = failure; }
            return new EngineValidationFailure(failure.Message);
        }
        if (outcome is StorageFailure storage) { return storage; }
        if (outcome is not QueueMutation) { return new StorageFailure("Missing queue acknowledgement."); }
        trace?.RecordAck(op.Collection, lease);
        results.Add(new TransactionResultItem(op.Op, op.Collection, op.Id, null));
        return null;
    }
}
