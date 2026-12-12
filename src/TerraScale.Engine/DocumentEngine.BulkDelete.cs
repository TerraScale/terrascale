using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int DeleteBatchChunkSize = 500;

    private readonly record struct BulkIdRow(string Id, long Rowid);

    private async ValueTask<BulkWriteOutcome> RunBulkDeleteOnConnectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        FilterNode where,
        IReadOnlyList<string> candidates,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadCatalogAsync(databaseKey, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure loadFailure)
            {
                return loadFailure;
            }

            if (loaded is not CompiledSchemaCatalog catalog || !catalog.TryGetCollection(collectionName, out var compiled))
            {
                return new CollectionNotFound(collectionName);
            }

            var compiledWhere = QueryCompiler.CompileWhere(compiled.Schema, where, catalog.Schemas, "t0");
            if (compiledWhere is QueryCompileError whereError)
            {
                return new EngineValidationFailure(whereError.Message);
            }

            var clause = compiledWhere switch
            {
                CompiledWhere w => w,
                QueryCompileError => new CompiledWhere("1 = 0", []),
            };

            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
            {
                return refused;
            }

            var slot = _hot.Peek(databaseKey);
            await using var tx = opened;

            var applied = await WithinDeadlineAsync(
                conn,
                SqliteAdapter.ReadCommandTimeout,
                token => SelectAndApplyBulkDeleteAsync(conn, tx, slot, catalog, compiled, clause, candidates, token),
                static budget => new BulkApplied(StorageFailure.WriteTimedOut(budget), []),
                cancellationToken).ConfigureAwait(false);
            if (applied.Outcome is not BulkWriteResponse response)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return applied.Outcome;
            }

            if (applied.Ops.Count == 0)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return response;
            }

            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, applied.Ops, cancellationToken).ConfigureAwait(false);
            return commit switch
            {
                int => response,
                SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
                SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
                SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<BulkApplied> SelectAndApplyBulkDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        CompiledWhere clause,
        IReadOnlyList<string> candidates,
        CancellationToken cancellationToken)
    {
        List<(string Name, object? Value)> selectParams =
        [
            .. clause.Parameters,
            ("@bulkLimit", MaxBulkDocuments + 1),
            ("@bulkIds", JsonSerializer.Serialize(candidates, EngineJson.Options)),
        ];
        var selected = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT t0.id, t0.rowid FROM {compiled.QuotedTable} t0 WHERE t0.id IN (SELECT value FROM json_each(@bulkIds)) AND ({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;",
            selectParams,
            static reader => new BulkIdRow(reader.GetString(0), reader.GetInt64(1)),
            cancellationToken).ConfigureAwait(false);

        var rows = selected switch
        {
            IReadOnlyList<BulkIdRow> found => found,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (rows is null)
        {
            return selected switch
            {
                SqliteBusy b => new BulkApplied(StorageFailure.Busy(b.Detail), []),
                SqliteStorageFailure f => new BulkApplied(new StorageFailure(f.Detail), []),
                IReadOnlyList<BulkIdRow> => new BulkApplied(new StorageFailure("Bulk delete selection failed."), []),
            };
        }
        if (rows.Count > MaxBulkDocuments)
        {
            return new BulkApplied(new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."), []);
        }
        if (rows.Count == 0)
        {
            return new BulkApplied(new BulkWriteResponse(0, 0, []), []);
        }

        return await ApplyBulkDeleteAsync(conn, tx, slot, catalog, compiled, rows, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<BulkApplied> ApplyBulkDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        IReadOnlyList<BulkIdRow> rows,
        CancellationToken cancellationToken)
    {
        var needReinstate = false;
        if (compiled.HasUniqueGroups)
        {
            var check = await OpLogApplier.HasDisplacedUniquesAsync(conn, tx, slot, cancellationToken).ConfigureAwait(false);
            switch (check)
            {
                case bool present:
                    needReinstate = present;
                    break;
                case StorageFailure f:
                    return new BulkApplied(f, []);
            }
        }

        if (!compiled.HasCascadeChildren && !needReinstate && !compiled.HasRefFields)
        {
            if (!compiled.HasDeleteChildren) { return ApplyBulkDeleteFast(conn, tx, compiled, rows, cancellationToken); }

            var refresh = new FtsIndex.PendingRefresh();
            var failure = await refresh.CollectBulkAsync(conn, tx, compiled, rows.Select(static row => row.Id), cancellationToken).ConfigureAwait(false);
            if (failure is { } error) { return new BulkApplied(MapBulkWriteError(error), []); }

            var result = ApplyBulkDeleteFast(conn, tx, compiled, rows, cancellationToken);
            if (result.Outcome is not BulkWriteResponse) { return result; }

            var refreshed = await refresh.ApplyAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            return refreshed is int ? result : new BulkApplied(MapBulkWriteError(refreshed), []);
        }

        var pending = new List<PendingOp>(rows.Count);
        var deleted = new List<string>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var deleteHlc = Clock.Next();
            var outcome = await DeleteInTransactionAsync(conn, tx, slot, catalog, compiled, rows[i].Id, deleteHlc, cancellationToken, knownRowid: rows[i].Rowid).ConfigureAwait(false);
            switch (outcome)
            {
                case DocumentDeleted done:
                    pending.Add(DocumentDeleteOp(compiled.Schema.Name, done, deleteHlc));
                    deleted.Add(done.Id);
                    break;
                case DocumentNotFound:
                    break;
                case CollectionNotFound nf:
                    return new BulkApplied(nf, []);
                case ForeignKeyFailure fk:
                    return new BulkApplied(fk, []);
                case StorageFailure f:
                    return new BulkApplied(f, []);
            }
        }

        return new BulkApplied(new BulkWriteResponse(rows.Count, deleted.Count, deleted), pending);
    }

    private BulkApplied ApplyBulkDeleteFast(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        IReadOnlyList<BulkIdRow> rows,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        for (var offset = 0; offset < rows.Count; offset += DeleteBatchChunkSize)
        {
            var count = Math.Min(DeleteBatchChunkSize, rows.Count - offset);
            if (compiled.HasSearchableFields)
            {
                var ftsOutcome = ExecuteBatchDeleteIn(conn, tx, compiled.QuotedFtsTable, "rowid", rows, offset, count, useRowid: true);
                if (ftsOutcome is not int)
                {
                    return new BulkApplied(MapBulkWriteError(ftsOutcome), []);
                }
            }

            var tableOutcome = ExecuteBatchDeleteIn(conn, tx, compiled.QuotedTable, "id", rows, offset, count, useRowid: false);
            if (tableOutcome is not int)
            {
                return new BulkApplied(MapBulkWriteError(tableOutcome), []);
            }
        }

        var pending = new List<PendingOp>(rows.Count);
        var deleted = new List<string>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var id = rows[i].Id;
            pending.Add(DocumentDeleteOp(compiled.Schema.Name, new DocumentDeleted(compiled.Schema.Name, id), Clock.Next()));
            deleted.Add(id);
        }

        return new BulkApplied(new BulkWriteResponse(rows.Count, deleted.Count, deleted), pending);
    }

    private static SqliteWriteOutcome ExecuteBatchDeleteIn(
        SqliteConnection conn,
        SqliteTransaction tx,
        string quotedTable,
        string columnName,
        IReadOnlyList<BulkIdRow> rows,
        int offset,
        int count,
        bool useRowid)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append("DELETE FROM ").Append(quotedTable).Append(" WHERE ").Append(columnName).Append(" IN (");
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandTimeout = SqliteAdapter.CommandTimeoutSeconds;
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }
                var name = $"@k{i}";
                sb.Append(name);
                cmd.Parameters.AddWithValue(name, useRowid ? rows[offset + i].Rowid : rows[offset + i].Id);
            }
            sb.Append(");");
            cmd.CommandText = sb.ToString();
            return cmd.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            return SqliteAdapter.MapWriteError(ex);
        }
    }

    private static async ValueTask<DeletedRefsOutcome> ReadDeletedRefsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        long rowid,
        CancellationToken cancellationToken)
    {
        var refFields = schema.Fields.Where(static f => f.Type == FieldType.Ref).ToArray();
        if (refFields.Length == 0)
        {
            return new DeletedRefs(null);
        }

        var columns = string.Join(", ", refFields.Select(static f => Identifiers.Quote(Identifiers.FieldColumn(f.Name))));
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {columns} FROM {table} WHERE rowid = @rowid;",
            [("@rowid", rowid)],
            reader => ReadRefValues(reader, refFields),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<Dictionary<string, string>> found => new DeletedRefs(found.Count > 0 ? found[0] : null),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static Dictionary<string, string> ReadRefValues(SqliteDataReader reader, FieldDefinition[] refFields)
    {
        var values = new Dictionary<string, string>(refFields.Length, StringComparer.Ordinal);
        for (var i = 0; i < refFields.Length; i++)
        {
            if (!reader.IsDBNull(i))
            {
                values[refFields[i].Name] = reader.GetString(i);
            }
        }

        return values;
    }

    private static DeleteDocumentOutcome DeleteFastRaw(
        SqliteConnection conn,
        CompiledCollection compiled,
        string id,
        long? knownRowid,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(conn);
        if (knownRowid is { } providedRowid)
        {
            if (compiled.HasSearchableFields && ExecuteFtsDeleteRaw(db, compiled, providedRowid) is { } ftsErr)
            {
                return MapDeleteError(ftsErr);
            }
            if (ExecuteDeleteByIdRaw(db, compiled, id, out _) is { } deleteErr)
            {
                return MapDeleteError(deleteErr);
            }
            return new DocumentDeleted(compiled.Schema.Name, id);
        }

        if (!compiled.HasSearchableFields)
        {
            if (ExecuteDeleteByIdRaw(db, compiled, id, out var changes) is { } deleteErr)
            {
                return MapDeleteError(deleteErr);
            }
            return changes > 0 ? new DocumentDeleted(compiled.Schema.Name, id) : new DocumentNotFound(compiled.Schema.Name, id);
        }

        if (SqliteRaw.RentStatement(db, compiled.DeleteReturningRowidPositionalSql, out var lease) is { } prepErr)
        {
            return MapDeleteError(prepErr);
        }

        long rowid = 0;
        var found = false;
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW)
            {
                rowid = raw.sqlite3_column_int64(stmt, 0);
                found = true;
                healthy = raw.sqlite3_step(stmt) == raw.SQLITE_DONE;
            }
            else if (rc == raw.SQLITE_DONE)
            {
                healthy = true;
            }
            else
            {
                return MapDeleteError(SqliteRaw.MapError(db, rc));
            }
        }
        finally
        {
            lease.Return(healthy);
        }

        if (!found)
        {
            return new DocumentNotFound(compiled.Schema.Name, id);
        }

        return ExecuteFtsDeleteRaw(db, compiled, rowid) is { } ftsFail
            ? MapDeleteError(ftsFail)
            : new DocumentDeleted(compiled.Schema.Name, id);
    }

    private static SqliteWriteOutcome? ExecuteDeleteByIdRaw(sqlite3 db, CompiledCollection compiled, string id, out int changes)
    {
        changes = 0;
        if (SqliteRaw.RentStatement(db, compiled.DeleteByIdPositionalSql, out var lease) is { } prepErr)
        {
            return prepErr;
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            if (SqliteRaw.StepDone(db, stmt) is { } stepErr)
            {
                return stepErr;
            }

            changes = raw.sqlite3_changes(db);
            healthy = true;
            return null;
        }
        finally
        {
            lease.Return(healthy);
        }
    }
}
