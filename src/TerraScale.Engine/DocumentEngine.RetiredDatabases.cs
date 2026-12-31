using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly union RetireDatabaseOutcome(DatabaseDeleted, DocumentNotFound, CollectionNotFound, StorageFailure);

public sealed partial class DocumentEngine
{
    public bool HoldsCollection(string databaseKey, string collection) =>
        _hot.Peek(databaseKey) is { State: HotState.Hot, Catalog: { } catalog } && catalog.TryGetCollection(collection, out _);

    private const string DeleteNamesRecordSql = $"""
        SELECT EXISTS (
            SELECT 1 FROM _ts_db_tombstones t
            JOIN _ts_oplog o ON o.origin_node = t.origin_node AND o.hlc = t.hlc AND o.kind = '{OpLogKinds.DatabaseDelete}'
            JOIN _ts_doc_versions v ON v.collection = @collection AND v.doc_id = @record AND v.hlc < t.hlc
            WHERE t.database_key = @key AND json_extract(o.payload, '$.recordId') = @record);
        """;

    public async ValueTask<DeleteMarkOutcome> DeleteNamesRecordAsync(string databaseKey, string recordCollection, string recordId, CancellationToken cancellationToken = default)
    {
        var opened = await OpenAndBootstrapAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => new StorageFailure("The system database could not be opened."),
            };
        }

        await using (conn)
        {
            var named = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                DeleteNamesRecordSql,
                [("@key", databaseKey), ("@collection", recordCollection), ("@record", recordId)],
                static reader => reader.GetBoolean(0),
                cancellationToken).ConfigureAwait(false);
            return named switch
            {
                IReadOnlyList<bool> rows => rows.Count > 0 && rows[0],
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    public async ValueTask<RetireDatabaseOutcome> RetireDatabaseAsync(
        string databaseKey,
        string recordId,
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
            retired = await RecordRetirementAsync(databaseKey, recordId, systemRecords, cancellationToken).ConfigureAwait(false);
            if (retired is long hlc)
            {
                _pendingRemoteDeletes.AddOrUpdate(databaseKey, hlc, (_, known) => Math.Max(known, hlc));
                RaiseDatabaseDeleted(new DatabaseDeletedEvent(databaseKey, hlc, Remote: false));
                WakePendingDatabaseDeletes();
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

    private async ValueTask<PeerCursorOrMissing> RecordRetirementAsync(string databaseKey, string recordId, IReadOnlyList<TransactionOperation> records, CancellationToken cancellationToken)
    {
        BumpTombstoneEpoch(databaseKey);
        try
        {
            await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
            var opened = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
            return opened switch
            {
                SqliteConnection conn => await WriteRetirementAsync(conn, databaseKey, recordId, records, cancellationToken).ConfigureAwait(false),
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
        string recordId,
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
            var results = new TransactionResults(records.Count, false);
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

            var marked = await MarkRetiredAsync(conn, tx, databaseKey, recordId, cancellationToken).ConfigureAwait(false);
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

    private async ValueTask<MarkRetiredOutcome> MarkRetiredAsync(SqliteConnection conn, SqliteTransaction tx, string databaseKey, string recordId, CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var entry = OpLogWriter.CreateLocal(
            nodeId,
            Clock.Next(),
            OpLogKinds.DatabaseDelete,
            OpLogKinds.DatabaseDeleteCollection,
            null,
            EngineJson.SerializeDatabaseDelete(new DatabaseDeletePayload(databaseKey, recordId)),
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
                [("@key", databaseKey), ("@opId", entry.OpId), ("@hlc", entry.Hlc), ("@origin", nodeId), ("@reason", "The files of this database are being removed."), ("@attempts", 0), ("@at", now), ("@seeded", MadeHereMark)],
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

    private const long MadeHereMark = -1;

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
                """
                SELECT t.database_key, EXISTS (
                    SELECT 1 FROM _ts_dead_letters d
                    WHERE d.letter_id = @prefix || t.database_key AND d.reason_code = @code AND d.hlc <= t.hlc)
                FROM _ts_db_tombstones t WHERE t.deleted_at < @before;
                """,
                [("@before", QueryCompiler.FormatTimestamp(deletedBefore)), ("@prefix", DeadLetterReasons.DatabaseNewerOps + ":"), ("@code", DeadLetterReasons.DatabaseNewerOps)],
                static reader => (Key: reader.GetString(0), Unresolved: reader.GetBoolean(1)),
                cancellationToken).ConfigureAwait(false);
            return rows is IReadOnlyList<(string Key, bool Unresolved)> keys
                ? [.. keys.Where(row => !_pendingRemoteDeletes.ContainsKey(row.Key) && (row.Unresolved || DatabaseExists(row.Key))).Select(row => row.Key)]
                : [];
        }
    }

    public async ValueTask<StorageFailure?> ResolveDiscardedDeleteAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey) || IsPlatformDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (DatabaseExists(databaseKey) || _pendingRemoteDeletes.ContainsKey(databaseKey))
        {
            return StorageFailure.Busy("The database has not finished retiring.");
        }

        return await WithSystemConnectionAsync(
            async conn => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                transaction: null,
                """
                DELETE FROM _ts_dead_letters
                WHERE letter_id = @id AND reason_code = @code AND kind = @kind
                  AND hlc <= (SELECT hlc FROM _ts_db_tombstones WHERE database_key = @key);
                """,
                [("@id", $"{DeadLetterReasons.DatabaseNewerOps}:{databaseKey}"), ("@code", DeadLetterReasons.DatabaseNewerOps), ("@kind", OpLogKinds.DatabaseDelete), ("@key", databaseKey)],
                cancellationToken).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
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
