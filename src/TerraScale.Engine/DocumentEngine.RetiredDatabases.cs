using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly union RetireDatabaseOutcome(DatabaseDeleted, DocumentNotFound, CollectionNotFound, StorageFailure);

public sealed partial class DocumentEngine
{
    private readonly Channel<bool> _ownDeletes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public async ValueTask WaitForOwnDatabaseDeleteAsync(CancellationToken cancellationToken) =>
        _ = await _ownDeletes.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);

    public bool HoldsCollection(string databaseKey, string collection) =>
        _hot.Peek(databaseKey) is { State: HotState.Hot, Catalog: { } catalog } && catalog.TryGetCollection(collection, out _);

    public async ValueTask<RetireDatabaseOutcome> RetireDatabaseAsync(
        string databaseKey,
        IReadOnlyList<TransactionOperation> systemRecords,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(systemRecords);
        if (!Identifiers.IsValidDatabaseKey(databaseKey) || IsPlatformDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        if (RefusesLocalWrite(databaseKey) || RefusesLocalWrite(SystemDatabaseKey))
        {
            return StorageFailure.Retiring;
        }

        PeerCursorOrMissing retired;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            retired = await RecordRetirementAsync(databaseKey, systemRecords, cancellationToken).ConfigureAwait(false);
            if (retired is long hlc)
            {
                _pendingRemoteDeletes.AddOrUpdate(databaseKey, hlc, (_, known) => Math.Max(known, hlc));
                RaiseDatabaseDeleted(new DatabaseDeletedEvent(databaseKey, hlc, Remote: false));
                _ownDeletes.Writer.TryWrite(true);
            }
        }

        return retired switch
        {
            long => new DatabaseDeleted(databaseKey),
            DocumentNotFound missing => missing,
            CollectionNotFound missing => missing,
            StorageFailure failure => failure,
        };
    }

    private readonly union PeerCursorOrMissing(long, DocumentNotFound, CollectionNotFound, StorageFailure);

    private async ValueTask<PeerCursorOrMissing> RecordRetirementAsync(string databaseKey, IReadOnlyList<TransactionOperation> records, CancellationToken cancellationToken)
    {
        BumpTombstoneEpoch(databaseKey);
        try
        {
            await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
            var opened = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
            return opened switch
            {
                SqliteConnection conn => await WriteRetirementAsync(conn, databaseKey, records, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            BumpTombstoneEpoch(databaseKey);
        }
    }

    private async ValueTask<PeerCursorOrMissing> WriteRetirementAsync(
        SqliteConnection conn,
        string databaseKey,
        IReadOnlyList<TransactionOperation> records,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var slot = _hot.Peek(SystemDatabaseKey);
            var loaded = await LoadCatalogForSlotAsync(slot, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (loaded is not CompiledSchemaCatalog catalog)
            {
                return loaded is StorageFailure unread ? unread : new StorageFailure("The system catalog could not be read.");
            }

            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
            {
                return refused;
            }

            await using var tx = opened;
            var results = new List<TransactionResultItem>(records.Count);
            var pendingOps = new List<PendingOp>(records.Count);
            for (var i = 0; i < records.Count; i++)
            {
                if (!catalog.TryGetCollection(records[i].Collection, out var compiled))
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return new CollectionNotFound(records[i].Collection);
                }

                var step = await ExecuteTransactionOperationAsync(conn, tx, slot, SystemDatabaseKey, catalog, compiled, records[i], i, results, pendingOps, cancellationToken).ConfigureAwait(false);
                if (step is { } stopped)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return RetirementStopped(stopped);
                }
            }

            var marked = await MarkRetiredAsync(conn, tx, databaseKey, cancellationToken).ConfigureAwait(false);
            if (marked is not OpLogEntry entry)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return marked is StorageFailure unmarked ? unmarked : new StorageFailure("The deletion could not be recorded.");
            }

            var committed = MapReplicationWriteFailure(await CommitWithOpLogAsync(conn, tx, SystemDatabaseKey, pendingOps, entry, cancellationToken).ConfigureAwait(false));
            if (committed is { } uncommitted)
            {
                return uncommitted;
            }

            _hot.Peek(SystemDatabaseKey)?.UpsertTombstone(databaseKey, entry.Hlc, nodeId);
            return entry.Hlc;
        }
    }

    private ValueTask<SqliteWriteOutcome> CommitWithOpLogAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        List<PendingOp> ops,
        CancellationToken cancellationToken) =>
        CommitWithOpLogAsync(conn, tx, databaseKey, ops, appended: null, cancellationToken);

    private readonly union MarkRetiredOutcome(OpLogEntry, StorageFailure);

    private async ValueTask<MarkRetiredOutcome> MarkRetiredAsync(SqliteConnection conn, SqliteTransaction tx, string databaseKey, CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var entry = OpLogWriter.CreateLocal(
            nodeId,
            Clock.Next(),
            OpLogKinds.DatabaseDelete,
            OpLogKinds.DatabaseDeleteCollection,
            null,
            EngineJson.SerializeDatabaseDelete(new DatabaseDeletePayload(databaseKey)),
            now,
            timeProvider);
        var written = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                ReplicationSchema.UpsertTombstoneSql,
                [("@key", databaseKey), ("@hlc", entry.Hlc), ("@origin", nodeId), ("@at", now)],
                cancellationToken).ConfigureAwait(false))
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                ReplicationSchema.UpsertPendingDatabaseDeleteSql,
                [("@key", databaseKey), ("@opId", entry.OpId), ("@hlc", entry.Hlc), ("@origin", nodeId), ("@reason", "The files of this database are being removed."), ("@attempts", 0), ("@at", now)],
                cancellationToken).ConfigureAwait(false));
        if (written is { } failure)
        {
            return failure;
        }

        return await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) switch
        {
            OpLogEntry appended => appended,
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static PeerCursorOrMissing RetirementStopped(TransactionOutcome stopped) => stopped switch
    {
        TransactionResponse => new StorageFailure("Unexpected result of a step of the database delete."),
        CollectionNotFound missing => missing,
        DocumentNotFound missing => missing,
        EngineValidationFailure invalid => new StorageFailure(invalid.Message),
        UniqueConstraintFailure unique => new StorageFailure(unique.Detail),
        ForeignKeyFailure reference => new StorageFailure(reference.Detail),
        StorageFailure failure => failure,
    };

    private bool IsOwnDelete(PendingDatabaseDeleteInfo pending) =>
        !pending.Seeded && string.Equals(pending.OriginNode, nodeId, StringComparison.Ordinal);

    private async ValueTask<RemoteDeleteVerdict> RemoveOwnDeletedLockedAsync(PendingDatabaseDeleteInfo pending, CancellationToken cancellationToken)
    {
        var databaseKey = pending.DatabaseKey;
        if (!_pendingRemoteDeletes.TryGetValue(databaseKey, out var known) || known != pending.Hlc)
        {
            return new RemoteDeleteSettled();
        }

        var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken, discard: true).ConfigureAwait(false);
        if (!exclusive.Acquired)
        {
            return new RemoteDeleteBusy(exclusive.ActiveReaders);
        }

        try
        {
            RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            EndExclusive(exclusive);
            return new StorageFailure($"The files of '{databaseKey}' could not be removed: {exception.Message}");
        }

        ForgetReplicationBacklog(databaseKey);
        return new RemoteDeleteApplied();
    }

    public async ValueTask<IReadOnlyList<string>> ListDeletedDatabasesStillHereAsync(DateTimeOffset deletedBefore, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(SystemDatabaseKey))
        {
            return [];
        }

        var opened = await OpenAndBootstrapAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return [];
        }

        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT database_key FROM _ts_db_tombstones WHERE deleted_at < @before;",
                [("@before", QueryCompiler.FormatTimestamp(deletedBefore))],
                static reader => reader.GetString(0),
                cancellationToken).ConfigureAwait(false);
            return rows is IReadOnlyList<string> keys ? [.. keys.Where(key => !_pendingRemoteDeletes.ContainsKey(key) && DatabaseExists(key))] : [];
        }
    }

    public async ValueTask<StorageFailure?> SettleOwnDeleteAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (_pendingRemoteDeletes.IsEmpty || !_pendingRemoteDeletes.ContainsKey(databaseKey))
        {
            return null;
        }

        return await SettlePendingDeleteBeforeNewerOpsAsync(databaseKey, cancellationToken).ConfigureAwait(false) switch
        {
            PendingDeleteClear => null,
            PendingDeleteBlocks blocked => StorageFailure.Busy(blocked.Reason),
            StorageFailure failure => failure,
        };
    }
}
