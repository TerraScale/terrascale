using System.Buffers;
using System.Runtime.CompilerServices;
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

    private readonly record struct BulkIdRow(string Id, long Rowid, IReadOnlyDictionary<string, string>? Refs);

    private sealed class RefDeletePlan(FieldDefinition[] refFields, string refColumnsT0Sql, string deleteReturningRefsPositionalSql)
    {
        public readonly FieldDefinition[] RefFields = refFields;
        public readonly string RefColumnsT0Sql = refColumnsT0Sql;
        public readonly string DeleteReturningRefsPositionalSql = deleteReturningRefsPositionalSql;
    }

    private static readonly ConditionalWeakTable<CompiledCollection, RefDeletePlan> RefDeletePlans = new();

    private static RefDeletePlan GetOrBuildRefDeletePlan(CompiledCollection compiled) =>
        RefDeletePlans.GetValue(compiled, static c => BuildRefDeletePlan(c));

    private static RefDeletePlan BuildRefDeletePlan(CompiledCollection compiled)
    {
        var refFields = compiled.Schema.Fields.Where(static f => f.Type == FieldType.Ref).ToArray();
        var t0Cols = new StringBuilder();
        var retCols = new StringBuilder("DELETE FROM ").Append(compiled.QuotedTable).Append(" WHERE id = ?1 RETURNING rowid");
        for (var i = 0; i < refFields.Length; i++)
        {
            var q = Identifiers.Quote(Identifiers.FieldColumn(refFields[i].Name));
            t0Cols.Append(", t0.").Append(q);
            retCols.Append(", ").Append(q);
        }
        retCols.Append(';');
        return new RefDeletePlan(refFields, t0Cols.ToString(), retCols.ToString());
    }

    private bool TryBulkDeleteRawWithSlot(
        DbLeaseSlot slot,
        string databaseKey,
        string collectionName,
        FilterNode where,
        Func<int, bool>? tryReserve,
        ref DeferredCommitBuffer deferredCommits,
        CancellationToken cancellationToken,
        out BulkWriteOutcome outcome)
    {
        if (slot.Catalog is not { } catalog) { outcome = default; return false; }
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { outcome = new CollectionNotFound(collectionName); return true; }

        var compiledWhere = QueryCompiler.CompileWhere(compiled.Schema, where, catalog.Schemas, "t0", compiled: compiled);
        if (compiledWhere is QueryCompileError whereError) { outcome = new EngineValidationFailure(whereError.Message); return true; }
        var clause = compiledWhere switch { CompiledWhere w => w, QueryCompileError => new CompiledWhere("1 = 0", []) };

        if (compiled.HasCascadeChildren || compiled.HasDeleteChildren || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1))
        {
            outcome = default;
            return false;
        }

        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentLocalRawWriter(slot, databaseKey, out var writer)) { outcome = default; return false; }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            var hasDeadline = BeginFastDeadline(db, state, SqliteAdapter.ReadCommandTimeout, cancellationToken);
            try
            {
                if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }
                var committed = false;
                try
                {
                    var selected = SelectBulkDeleteRowsRaw(db, compiled, clause, out var rows, cancellationToken);
                    if (hasDeadline && EndFastDeadline(state)) { hasDeadline = false; outcome = StorageFailure.WriteTimedOut(SqliteAdapter.ReadCommandTimeout); return true; }
                    if (selected is { } selectErr) { outcome = selectErr; return true; }
                    if (rows.Count > MaxBulkDocuments) { outcome = new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."); return true; }
                    if (rows.Count == 0) { outcome = new BulkWriteResponse(0, 0, []); return true; }
                    if (tryReserve is not null && !tryReserve(rows.Count)) { outcome = new BulkWriteLimitExceeded(); return true; }

                    var applied = ApplyBulkDeleteFastRaw(db, databaseKey, compiled, rows, out var utcNow, cancellationToken);
                    if (applied.Outcome is not BulkWriteResponse response) { outcome = applied.Outcome; return true; }

                    Span<byte> nowBuf = stackalloc byte[28];
                    var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                    var commit = CommitBatchWriteRaw(
                        db, state, slot, databaseKey, applied.Ops, hasEpoch ? cachedEpoch : CollectionEpoch.None, null,
                        utcNow.ToUnixTimeMilliseconds(), nowUtf8, compiled.NameUtf8, ref deferredCommits, out _, out _, cancellationToken);
                    if (commit is int) { committed = true; outcome = response; return true; }
                    outcome = MapBulkWriteError(commit);
                    return true;
                }
                finally { if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
            }
            finally { if (hasDeadline) { EndFastDeadline(state); } }
        }
    }

    private static BulkWriteOutcome? SelectBulkDeleteRowsRaw(
        sqlite3 db,
        CompiledCollection compiled,
        CompiledWhere clause,
        out List<BulkIdRow> rows,
        CancellationToken cancellationToken)
    {
        rows = new List<BulkIdRow>(64);
        var refPlan = compiled.HasRefFields ? GetOrBuildRefDeletePlan(compiled) : null;
        var sql = $"SELECT t0.id, t0.rowid{refPlan?.RefColumnsT0Sql} FROM {compiled.QuotedTable} t0 WHERE ({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;";
        if (SqliteRaw.Prepare(db, sql, out var stmt) is { } prepErr) { return MapBulkWriteError(prepErr); }
        try
        {
            SqliteRaw.BindNamedParameters(stmt, clause.Parameters);
            var limitIdx = raw.sqlite3_bind_parameter_index(stmt, "@bulkLimit");
            if (limitIdx > 0) { raw.sqlite3_bind_int64(stmt, limitIdx, MaxBulkDocuments + 1); }

            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if ((rows.Count & 63) == 0 && rows.Count > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                var id = Encoding.UTF8.GetString(raw.sqlite3_column_blob(stmt, 0));
                var rowid = raw.sqlite3_column_int64(stmt, 1);
                IReadOnlyDictionary<string, string>? refs = null;
                if (refPlan is not null)
                {
                    refs = ReadRawRefValues(stmt, 0, refPlan.RefFields, startOrdinal: 2);
                }
                rows.Add(new BulkIdRow(id, rowid, refs));
            }
            if (rc == raw.SQLITE_DONE) { return null; }
            return MapBulkWriteError(SqliteRaw.MapError(db, rc));
        }
        finally { stmt.Dispose(); }
    }

    private static Dictionary<string, string>? ReadRawRefValues(sqlite3_stmt stmt, nint pStmt, FieldDefinition[] refFields, int startOrdinal)
    {
        Dictionary<string, string>? values = null;
        for (var i = 0; i < refFields.Length; i++)
        {
            var col = startOrdinal + i;
            if ((pStmt != 0 ? NativeSqlite.ColumnType(pStmt, col) : raw.sqlite3_column_type(stmt, col)) != raw.SQLITE_NULL)
            {
                var span = pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, col) : raw.sqlite3_column_blob(stmt, col);
                (values ??= new Dictionary<string, string>(refFields.Length, StringComparer.Ordinal))[refFields[i].Name] = Encoding.UTF8.GetString(span);
            }
        }
        return values;
    }

    private async ValueTask<BulkWriteOutcome> RunBulkDeleteOnConnectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        FilterNode where,
        Func<int, bool>? tryReserve,
        CancellationToken cancellationToken,
        bool disposeConnection = true)
    {
        try
        {
            var loaded = await LoadCatalogAsync(databaseKey, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure loadFailure) { return loadFailure; }
            if (loaded is not CompiledSchemaCatalog catalog || !catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }

            var compiledWhere = QueryCompiler.CompileWhere(compiled.Schema, where, catalog.Schemas, "t0", compiled: compiled);
            if (compiledWhere is QueryCompileError whereError) { return new EngineValidationFailure(whereError.Message); }
            var clause = compiledWhere switch { CompiledWhere w => w, QueryCompileError => new CompiledWhere("1 = 0", []) };

            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused)) { return refused; }

            var slot = _hot.Peek(databaseKey);
            await using var tx = opened;

            var applied = await WithinDeadlineAsync(
                conn,
                SqliteAdapter.ReadCommandTimeout,
                token => SelectAndApplyBulkDeleteAsync(conn, tx, slot, databaseKey, catalog, compiled, clause, token),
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
            if (tryReserve is not null && !tryReserve(response.Affected))
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return new BulkWriteLimitExceeded();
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
        finally { if (disposeConnection) { await conn.DisposeAsync().ConfigureAwait(false); } }
    }

    private async ValueTask<BulkApplied> SelectAndApplyBulkDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        CompiledWhere clause,
        CancellationToken cancellationToken)
    {
        var db = SqliteRaw.GetHandle(conn);
        if (SelectBulkDeleteRowsRaw(db, compiled, clause, out var rows, cancellationToken) is { } err)
        {
            return new BulkApplied(err, []);
        }
        if (rows.Count > MaxBulkDocuments)
        {
            return new BulkApplied(new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."), []);
        }
        if (rows.Count == 0)
        {
            return new BulkApplied(new BulkWriteResponse(0, 0, []), []);
        }

        return await ApplyBulkDeleteAsync(conn, tx, slot, databaseKey, catalog, compiled, rows, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<BulkApplied> ApplyBulkDeleteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        string databaseKey,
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
                case bool present: needReinstate = present; break;
                case StorageFailure f: return new BulkApplied(f, []);
            }
        }

        if (!compiled.HasCascadeChildren && !needReinstate)
        {
            var db = SqliteRaw.GetHandle(conn);
            if (!compiled.HasDeleteChildren || rows.Count == 0) { return ApplyBulkDeleteFastRaw(db, databaseKey, compiled, rows, out _, cancellationToken); }

            var stampedAt = NextWriteTimestamp(databaseKey, db);
            var stamp = (stampedAt, Clock.NextBatch(rows.Count, stampedAt.ToUnixTimeMilliseconds()));
            var ids = rows.Select(static row => row.Id).ToList();
            var captured = await OpLogApplier.CaptureBulkSetNullAsync(conn, tx, compiled, ids, stamp.Item2, nodeId, cancellationToken).ConfigureAwait(false);
            if (captured is not int) { return new BulkApplied(MapBulkWriteError(captured), []); }

            var refresh = new FtsIndex.PendingRefresh();
            var failure = await refresh.CollectBulkAsync(conn, tx, compiled, ids, cancellationToken).ConfigureAwait(false);
            if (failure is { } error) { return new BulkApplied(MapBulkWriteError(error), []); }

            var result = ApplyBulkDeleteFastRaw(db, databaseKey, compiled, rows, out _, cancellationToken, stamp);
            if (result.Outcome is not BulkWriteResponse) { return result; }

            var refreshed = await refresh.ApplyAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            return refreshed is int ? result : new BulkApplied(MapBulkWriteError(refreshed), []);
        }

        var pending = new List<PendingOp>(rows.Count);
        var deleted = new List<string>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var deleteHlc = Clock.Next();
            var outcome = await DeleteInTransactionAsync(conn, tx, slot, catalog, compiled, rows[i].Id, deleteHlc, cancellationToken, knownRowid: rows[i].Rowid, databaseKey: databaseKey).ConfigureAwait(false);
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

    private BulkApplied ApplyBulkDeleteFastRaw(
        sqlite3 db,
        string databaseKey,
        CompiledCollection compiled,
        IReadOnlyList<BulkIdRow> rows,
        out DateTimeOffset utcNow,
        CancellationToken cancellationToken,
        (DateTimeOffset At, long FirstHlc)? stamped = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        for (var offset = 0; offset < rows.Count; offset += DeleteBatchChunkSize)
        {
            var count = Math.Min(DeleteBatchChunkSize, rows.Count - offset);
            if (compiled.HasFtsTable && compiled.HasSearchableFields)
            {
                if (ExecuteBatchDeleteInRaw(db, compiled.QuotedFtsTable, "rowid", rows, offset, count, useRowid: true) is { } ftsErr)
                {
                    utcNow = default;
                    return new BulkApplied(MapBulkWriteError(ftsErr), []);
                }
            }

            if (ExecuteBatchDeleteInRaw(db, compiled.QuotedTable, "id", rows, offset, count, useRowid: false) is { } tableErr)
            {
                utcNow = default;
                return new BulkApplied(MapBulkWriteError(tableErr), []);
            }
        }

        utcNow = stamped is { } given ? given.At : NextWriteTimestamp(databaseKey, db);
        var firstHlc = stamped is { } fixedStamp ? fixedStamp.FirstHlc : rows.Count > 0 ? Clock.NextBatch(rows.Count, utcNow.ToUnixTimeMilliseconds()) : 0L;
        var pending = new List<PendingOp>(rows.Count);
        var deleted = new List<string>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            pending.Add(DocumentDeleteOp(compiled.Schema.Name, new DocumentDeleted(compiled.Schema.Name, row.Id) { Refs = row.Refs }, firstHlc + i));
            deleted.Add(row.Id);
        }

        return new BulkApplied(new BulkWriteResponse(rows.Count, deleted.Count, deleted), pending);
    }

    private static SqliteWriteOutcome? ExecuteBatchDeleteInRaw(
        sqlite3 db,
        string quotedTable,
        string columnName,
        IReadOnlyList<BulkIdRow> rows,
        int offset,
        int count,
        bool useRowid)
    {
        var sb = new StringBuilder(quotedTable.Length + columnName.Length + 24 + (count * 5));
        sb.Append("DELETE FROM ").Append(quotedTable).Append(" WHERE ").Append(columnName).Append(" IN (");
        for (var i = 0; i < count; i++)
        {
            if (i > 0) { sb.Append(','); }
            sb.Append('?').Append(i + 1);
        }
        sb.Append(");");

        if (SqliteRaw.Prepare(db, sb.ToString(), out var stmt) is { } prepErr) { return prepErr; }
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (useRowid) { raw.sqlite3_bind_int64(stmt, i + 1, rows[offset + i].Rowid); }
                else { raw.sqlite3_bind_text(stmt, i + 1, rows[offset + i].Id); }
            }
            return SqliteRaw.StepDone(db, stmt);
        }
        finally { stmt.Dispose(); }
    }

    private static async ValueTask<DeletedRefsOutcome> ReadDeletedRefsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        long rowid,
        CancellationToken cancellationToken)
    {
        var refFields = schema.Fields.Where(static f => f.Type == FieldType.Ref).ToArray();
        if (refFields.Length == 0) { return new DeletedRefs(null); }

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
            if (!reader.IsDBNull(i)) { values[refFields[i].Name] = reader.GetString(i); }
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
        var db = SqliteRaw.GetHandle(conn);
        return ExecuteSingleDeleteRaw(db, SqliteAdapter.GetPooledHandleState(db), compiled, id, knownRowid, cancellationToken);
    }

    private static DeleteDocumentOutcome ExecuteSingleDeleteRaw(
        sqlite3 db,
        RawHandleState? state,
        CompiledCollection compiled,
        string id,
        long? knownRowid,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!compiled.HasRefFields && knownRowid is { } providedRowid)
        {
            if (ExecuteDeleteByIdRaw(db, state, compiled, id, out var changes) is { } deleteErr) { return MapDeleteError(deleteErr); }
            if (changes == 0) { return new DocumentNotFound(compiled.Schema.Name, id); }
            if (compiled.HasFtsTable && compiled.HasSearchableFields && ExecuteFtsDeleteRaw(db, state, compiled, providedRowid) is { } ftsErr) { return MapDeleteError(ftsErr); }
            return new DocumentDeleted(compiled.Schema.Name, id);
        }

        if (!compiled.HasRefFields && (!compiled.HasFtsTable || !compiled.HasSearchableFields))
        {
            if (ExecuteDeleteByIdRaw(db, state, compiled, id, out var changes) is { } deleteErr) { return MapDeleteError(deleteErr); }
            return changes > 0 ? new DocumentDeleted(compiled.Schema.Name, id) : new DocumentNotFound(compiled.Schema.Name, id);
        }

        var refPlan = compiled.HasRefFields ? GetOrBuildRefDeletePlan(compiled) : null;
        var sql = refPlan is not null ? refPlan.DeleteReturningRefsPositionalSql : compiled.DeleteReturningRowidPositionalSql;
        var useFastStep = state is { HasProgressHandler: false };
        long rowid = 0;
        IReadOnlyDictionary<string, string>? deletedRefs = null;
        var found = false;

        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return MapDeleteError(prepErr); }
            var healthy = false;
            try
            {
                if (StepDeleteReturning(db, stmt, pStmt, useFastStep, id, refPlan, out found, out rowid, out deletedRefs) is { } stepErr) { return MapDeleteError(stepErr); }
                healthy = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
            }
            finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
        }
        else
        {
            if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return MapDeleteError(prepErr); }
            var healthy = false; var wasReset = false; var added = false;
            try
            {
                var stmt = lease.Stmt!;
                var pStmt = lease.StmtPtr;
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                if (StepDeleteReturning(db, stmt, pStmt, useFastStep, id, refPlan, out found, out rowid, out deletedRefs) is { } stepErr) { return MapDeleteError(stepErr); }
                if (pStmt != 0) { healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; wasReset = healthy; }
                else { healthy = true; }
            }
            finally { if (added) { lease.Stmt!.DangerousRelease(); } lease.Return(healthy, alreadyReset: wasReset); }
        }

        if (!found) { return new DocumentNotFound(compiled.Schema.Name, id); }
        if (compiled.HasFtsTable && compiled.HasSearchableFields && ExecuteFtsDeleteRaw(db, state, compiled, rowid) is { } ftsFail) { return MapDeleteError(ftsFail); }
        return new DocumentDeleted(compiled.Schema.Name, id) { Refs = deletedRefs };
    }

    private static SqliteWriteOutcome? StepDeleteReturning(
        sqlite3 db, sqlite3_stmt stmt, nint pStmt, bool useFastStep, string id, RefDeletePlan? refPlan,
        out bool found, out long rowid, out IReadOnlyDictionary<string, string>? deletedRefs)
    {
        found = false; rowid = 0; deletedRefs = null;
        if (pStmt != 0)
        {
            Span<byte> idBuf = stackalloc byte[128];
            if (id.Length <= 128 && Ascii.FromUtf16(id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 1, idBuf[..idLen]); }
            else { NativeSqlite.BindText(pStmt, 1, id); }
            var rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
            if (rc == raw.SQLITE_ROW)
            {
                rowid = NativeSqlite.ColumnInt64(pStmt, 0);
                if (refPlan is not null) { deletedRefs = ReadRawRefValues(stmt, pStmt, refPlan.RefFields, startOrdinal: 1); }
                found = true;
                var doneRc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                return doneRc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, doneRc);
            }
            return rc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, rc);
        }

        raw.sqlite3_bind_text(stmt, 1, id);
        var fallbackRc = raw.sqlite3_step(stmt);
        if (fallbackRc == raw.SQLITE_ROW)
        {
            rowid = raw.sqlite3_column_int64(stmt, 0);
            if (refPlan is not null) { deletedRefs = ReadRawRefValues(stmt, 0, refPlan.RefFields, startOrdinal: 1); }
            found = true;
            var doneRc = raw.sqlite3_step(stmt);
            return doneRc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, doneRc);
        }
        return fallbackRc == raw.SQLITE_DONE ? null : SqliteRaw.MapError(db, fallbackRc);
    }

    private bool TryDeleteDocumentRawFast(string databaseKey, string collectionName, string id, CancellationToken cancellationToken, out DeleteDocumentOutcome outcome)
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
            try { succeeded = TryDeleteDocumentRawWithSlot(slot, databaseKey, collectionName, id, ref deferredCommits, cancellationToken, out outcome); }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryDeleteDocumentRawWithSlot(
        DbLeaseSlot slot, string databaseKey, string collectionName, string id,
        ref DeferredCommitBuffer deferredCommits, CancellationToken cancellationToken, out DeleteDocumentOutcome outcome)
    {
        if (slot.Catalog is not { } catalog) { outcome = default; return false; }
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { outcome = new CollectionNotFound(collectionName); return true; }
        if (!Identifiers.IsValidDocumentId(id)) { outcome = new DocumentNotFound(collectionName, id); return true; }
        if (compiled.HasDeleteChildren || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1)) { outcome = default; return false; }

        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentLocalRawWriter(slot, databaseKey, out var writer)) { outcome = default; return false; }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }
            var committed = false;
            try
            {
                var deleted = ExecuteSingleDeleteRaw(db, state, compiled, id, knownRowid: null, cancellationToken);
                if (deleted is not DocumentDeleted done) { outcome = deleted; return true; }

                var utcNow = NextWriteTimestamp(databaseKey, db);
                var nowMs = utcNow.ToUnixTimeMilliseconds();
                Span<byte> nowBuf = stackalloc byte[28];
                var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                var pendingOp = DocumentDeleteOp(compiled.Schema.Name, done, Clock.Next());
                var commit = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, hasEpoch ? cachedEpoch : CollectionEpoch.None, nowMs, nowUtf8, compiled.NameUtf8, ref deferredCommits, out _, out _, cancellationToken);
                if (commit is int) { committed = true; outcome = done; return true; }
                outcome = MapDeleteError(commit);
                return true;
            }
            finally { if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
        }
    }

    private static SqliteWriteOutcome? ExecuteDeleteByIdRaw(sqlite3 db, CompiledCollection compiled, string id, out int changes) =>
        ExecuteDeleteByIdRaw(db, SqliteAdapter.GetPooledHandleState(db), compiled, id, out changes);

    private static SqliteWriteOutcome? ExecuteDeleteByIdRaw(sqlite3 db, RawHandleState? state, CompiledCollection compiled, string id, out int changes)
    {
        changes = 0;
        if (SqliteRaw.RentStatement(db, state, compiled.DeleteByIdPositionalSql, out var lease) is { } prepErr) { return prepErr; }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, id);
            if (SqliteRaw.StepDone(db, stmt) is { } stepErr) { return stepErr; }

            changes = raw.sqlite3_changes(db);
            healthy = true;
            return null;
        }
        finally { lease.Return(healthy); }
    }

    private bool TryUpsertDocumentRawFast(string databaseKey, string collectionName, string id, JsonElement payload, CancellationToken cancellationToken, out WriteDocumentOutcome outcome)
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
            try { succeeded = TryUpsertDocumentRawWithSlot(slot, databaseKey, collectionName, id, payload, ref deferredCommits, cancellationToken, out outcome); }
            finally { ReleaseHotGate(slot, pinnedGate, ref fallbackGate); }
        }
        finally { FlushDeferredLocalCommits(databaseKey, ref deferredCommits); }
        return succeeded;
    }

    private bool TryUpsertDocumentRawWithSlot(
        DbLeaseSlot slot, string databaseKey, string collectionName, string id, JsonElement payload,
        ref DeferredCommitBuffer deferredCommits, CancellationToken cancellationToken, out WriteDocumentOutcome outcome)
    {
        if (slot.Catalog is not { } catalog) { outcome = default; return false; }
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { outcome = new CollectionNotFound(collectionName); return true; }
        if (compiled.Schema.Mode == CollectionMode.Schemaless || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1)) { outcome = default; return false; }
        if (CheckPayloadText(payload) is { } badText) { outcome = badText; return true; }

        var preparedOutcome = DocumentCodec.PrepareForWrite(compiled, id, payload, isPartialUpdate: false, existingData: null, timeProvider);
        if (preparedOutcome is DocumentValidationError invalid) { outcome = new EngineValidationFailure(invalid.Message); return true; }
        var prepared = preparedOutcome is PreparedDocument ready ? ready : default;
        if (!prepared.TextValidated && CheckTypedText(compiled.Schema, payload, partial: false, prepared) is { } nul) { outcome = nul; return true; }

        var opLogEnabled = IsDatabaseOpLogPersistenceEnabled(databaseKey);
        var hasEpoch = TryGetCachedLocalEpoch(slot, databaseKey, collectionName, out var cachedEpoch);
        if ((!hasEpoch && opLogEnabled) || !TryRentLocalRawWriter(slot, databaseKey, out var writer)) { outcome = default; return false; }

        using (writer)
        {
            var db = writer.Handle;
            var state = writer.State;
            if (!SqliteRaw.TryBeginImmediateRaw(db, state, out var refused)) { outcome = refused; return true; }
            var committed = false;
            try
            {
                if (ProbeExistsRaw(db, state, compiled, id, out var exists) is { } probeErr) { outcome = MapWriteError(probeErr); return true; }
                var utcNow = NextWriteTimestamp(databaseKey, db);
                var nowMs = utcNow.ToUnixTimeMilliseconds();
                Span<byte> nowBuf = stackalloc byte[28];
                var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
                var epoch = hasEpoch ? cachedEpoch : CollectionEpoch.None;

                StoredDocument doc;
                PendingOp pendingOp;
                if (!exists)
                {
                    var insertOutcome = ExecuteInsertPreparedRaw(db, state, compiled, prepared, utcNow, nowUtf8, out var snapshotUtf8, out var dataBytes, cancellationToken, databaseKey: databaseKey);
                    if (insertOutcome is not StoredDocument inserted) { outcome = insertOutcome; return true; }
                    var opOut = BuildPendingWriteOp(OpLogKinds.DocumentUpsert, compiled.Schema.Name, inserted, snapshotUtf8, dataBytes, nowUtf8);
                    if (opOut is not PendingOp op) { outcome = opOut switch { EngineValidationFailure v => v, PendingOp => new StorageFailure("Unexpected write op state.") }; return true; }
                    doc = inserted;
                    pendingOp = op;
                }
                else
                {
                    var updateOutcome = ExecuteUpsertOverwriteRaw(db, state, compiled, prepared, nowUtf8, cancellationToken, databaseKey);
                    if (updateOutcome is not StoredDocument updated) { outcome = updateOutcome; return true; }
                    ObserveWriteTimestamp(databaseKey, updated.UpdatedAt);
                    var opOut = DocumentWriteOp(OpLogKinds.DocumentUpsert, compiled.Schema.Name, updated);
                    if (opOut is not PendingOp op) { outcome = opOut switch { EngineValidationFailure v => v, PendingOp => new StorageFailure("Unexpected write op state.") }; return true; }
                    doc = updated;
                    pendingOp = op;
                }

                var commit = CommitSingleWriteRaw(db, state, slot, databaseKey, in pendingOp, epoch, nowMs, nowUtf8, compiled.NameUtf8, ref deferredCommits, out _, out _, cancellationToken);
                if (commit is int) { committed = true; outcome = doc; return true; }
                outcome = MapWriteError(commit);
                return true;
            }
            finally { if (!committed) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
        }
    }

    private static SqliteWriteOutcome? ProbeExistsRaw(sqlite3 db, RawHandleState state, CompiledCollection compiled, string id, out bool exists)
    {
        exists = false;
        if (SqliteRaw.BorrowExclusiveStatement(db, state, compiled.SelectCreatedAtPositionalSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return prepErr; }
        var healthy = false;
        try
        {
            int rc;
            if (pStmt != 0)
            {
                Span<byte> idBuf = stackalloc byte[128];
                if (id.Length <= 128 && Ascii.FromUtf16(id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 1, idBuf[..idLen]); }
                else { NativeSqlite.BindText(pStmt, 1, id); }
                rc = state.HasProgressHandler ? NativeSqlite.Step(pStmt) : NativeSqlite.StepFast(pStmt);
                if (rc == raw.SQLITE_ROW) { exists = true; healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; return null; }
                if (rc == raw.SQLITE_DONE) { healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; return null; }
                return SqliteRaw.MapError(db, rc);
            }
            raw.sqlite3_bind_text(stmt, 1, id);
            rc = raw.sqlite3_step(stmt);
            if (rc == raw.SQLITE_ROW) { exists = true; healthy = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; return null; }
            if (rc == raw.SQLITE_DONE) { healthy = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; return null; }
            return SqliteRaw.MapError(db, rc);
        }
        finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, compiled.SelectCreatedAtPositionalSql); } }
    }

    private unsafe WriteDocumentOutcome ExecuteUpsertOverwriteRaw(
        sqlite3 db, RawHandleState state, CompiledCollection compiled, PreparedDocument prepared, ReadOnlySpan<byte> nowUtf8, CancellationToken cancellationToken, string? databaseKey = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SqliteRaw.BorrowExclusiveStatement(db, state, compiled.UpdateReturningPositionalSql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr) { return MapWriteError(prepErr); }
        var compact = CompactStorageEnabled;
        var dictId = compact ? GetCollectionDictIdRaw(db, databaseKey, compiled) : 0UL;
        StoredDocument? stored = null; long rowid = 0; var healthy = false;
        try
        {
            if (pStmt != 0)
            {
                Span<byte> idBuf = stackalloc byte[128];
                var rawUtf8 = prepared.GetSourceUtf8Span();
                var useFastStep = !state.HasProgressHandler;
                fixed (byte* pRaw = rawUtf8)
                fixed (byte* pNow = nowUtf8)
                {
                    _ = pRaw; _ = pNow;
                    if (prepared.Id.Length <= 128 && Ascii.FromUtf16(prepared.Id.AsSpan(), idBuf, out var idLen) == OperationStatus.Done) { NativeSqlite.BindUtf8Static(pStmt, 1, idBuf[..idLen]); }
                    else { NativeSqlite.BindText(pStmt, 1, prepared.Id); }
                    NativeSqlite.BindUtf8Static(pStmt, 2, nowUtf8);
                    BindPreparedColumnsNative(pStmt, compiled, prepared, rawUtf8, startIndex: 3, compactStorage: compact, dictId: dictId);
                    var rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                    if (rc == raw.SQLITE_ROW)
                    {
                        stored = DocumentCodec.ReadRowRaw(compiled, stmt, pStmt);
                        rowid = NativeSqlite.ColumnInt64(pStmt, compiled.SelectColumnCount);
                        var doneRc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
                        if (doneRc != raw.SQLITE_DONE) { return MapWriteError(SqliteRaw.MapError(db, doneRc)); }
                    }
                    else if (rc != raw.SQLITE_DONE) { return MapWriteError(SqliteRaw.MapError(db, rc)); }
                }
                healthy = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
            }
            else
            {
                raw.sqlite3_bind_text(stmt, 1, prepared.Id);
                SqliteRaw.BindUtf8(stmt, 2, nowUtf8);
                BindPreparedColumns(stmt, compiled, prepared, startIndex: 3, compactStorage: compact, dictId: dictId);
                if (StepReturningRow(db, stmt, compiled, out stored, out rowid) is { } stepErr) { return MapWriteError(stepErr); }
                healthy = raw.sqlite3_reset(stmt) == raw.SQLITE_OK;
            }
        }
        finally { if (!healthy) { SqliteRaw.EvictExclusiveStatement(state, compiled.UpdateReturningPositionalSql); } }

        if (stored is null) { return new StorageFailure("Document update did not return the stored row."); }
        if (compiled.HasFtsTable && compiled.HasSearchableFields && rowid != 0)
        {
            var ftsErr = prepared.SearchTextUtf8Length > 0
                ? ExecuteFtsUpsertRawUtf8(db, state, compiled, rowid, prepared.Id, prepared.SearchTextUtf8.AsSpan(0, prepared.SearchTextUtf8Length), refresh: true)
                : prepared.SearchText.Length == 0
                    ? ExecuteFtsDeleteRaw(db, state, compiled, rowid)
                    : ExecuteFtsUpsertRaw(db, state, compiled, rowid, prepared.Id, prepared.SearchText, refresh: true);
            if (ftsErr is { } err) { return MapWriteError(err); }
        }
        return stored;
    }
}
