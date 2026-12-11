using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record BulkUpdateRequest(FilterNode? Where, JsonElement? Set);

public sealed record BulkDeleteRequest(FilterNode? Where);

public sealed record BulkWriteResponse(int Matched, int Affected, IReadOnlyList<string> Ids);

public readonly union BulkWriteOutcome(
    BulkWriteResponse,
    CollectionNotFound,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);

public sealed partial class DocumentEngine
{
    public const int MaxBulkDocuments = 1000;

    private const int UpdateBatchChunkSize = 500;

    private readonly record struct BulkRow(StoredDocument Doc, long Rowid);

    private readonly record struct BulkApplied(BulkWriteOutcome Outcome, IReadOnlyList<PendingOp> Ops);

    private readonly union BulkSelectOutcome(IReadOnlyList<string>, BulkWriteOutcome);

    public async ValueTask<BulkWriteOutcome> UpdateManyAsync(
        string databaseKey,
        string collectionName,
        BulkUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request?.Where is null)
        {
            return new EngineValidationFailure("Bulk update requires a 'where' filter.");
        }

        if (request.Set is not { ValueKind: JsonValueKind.Object } patch)
        {
            return new EngineValidationFailure("Bulk update requires a 'set' object.");
        }

        if (!Identifiers.IsValidName(collectionName))
        {
            return new CollectionNotFound(collectionName ?? string.Empty);
        }

        var selected = await SelectBulkCandidatesOutOfGateAsync(databaseKey, collectionName, request.Where, cancellationToken).ConfigureAwait(false);
        return selected switch
        {
            BulkWriteOutcome rejected => rejected,
            IReadOnlyList<string> { Count: 0 } => new BulkWriteResponse(0, 0, []),
            IReadOnlyList<string> candidates => await ApplyBulkUpdateLockedAsync(databaseKey, collectionName, request.Where, candidates, patch, cancellationToken).ConfigureAwait(false),
        };
    }

    public async ValueTask<BulkWriteOutcome> DeleteManyAsync(
        string databaseKey,
        string collectionName,
        BulkDeleteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request?.Where is null)
        {
            return new EngineValidationFailure("Bulk delete requires a 'where' filter.");
        }

        if (!Identifiers.IsValidName(collectionName))
        {
            return new CollectionNotFound(collectionName ?? string.Empty);
        }

        var selected = await SelectBulkCandidatesOutOfGateAsync(databaseKey, collectionName, request.Where, cancellationToken).ConfigureAwait(false);
        return selected switch
        {
            BulkWriteOutcome rejected => rejected,
            IReadOnlyList<string> { Count: 0 } => new BulkWriteResponse(0, 0, []),
            IReadOnlyList<string> candidates => await ApplyBulkDeleteLockedAsync(databaseKey, collectionName, request.Where, candidates, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<BulkSelectOutcome> SelectBulkCandidatesOutOfGateAsync(
        string databaseKey,
        string collectionName,
        FilterNode where,
        CancellationToken cancellationToken)
    {
        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => (BulkSelectOutcome)(BulkWriteOutcome)new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunReadAsync<BulkSelectOutcome>(
                conn,
                scope => SelectBulkCandidatesAsync(databaseKey, scope, collectionName, where, scope.Token),
                static failure => (BulkWriteOutcome)failure,
                cancellationToken).ConfigureAwait(false),
            SqliteBusy b => (BulkWriteOutcome)StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => (BulkWriteOutcome)new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<BulkSelectOutcome> SelectBulkCandidatesAsync(
        string databaseKey,
        ReadScope scope,
        string collectionName,
        FilterNode where,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => (BulkWriteOutcome)f,
            CompiledSchemaCatalog catalog when catalog.TryGetCollection(collectionName, out var compiled) =>
                await SelectBulkIdsAsync(scope.Conn, scope.Tx, compiled.Schema, catalog.Schemas, where, cancellationToken).ConfigureAwait(false),
            CompiledSchemaCatalog => (BulkWriteOutcome)new CollectionNotFound(collectionName),
        };
    }

    private static async ValueTask<BulkSelectOutcome> SelectBulkIdsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CollectionDefinition schema,
        Dictionary<string, CollectionDefinition> schemas,
        FilterNode where,
        CancellationToken cancellationToken)
    {
        var compiled = QueryCompiler.CompileWhere(schema, where, schemas, "t0");
        if (compiled is not CompiledWhere clause)
        {
            return compiled switch
            {
                QueryCompileError compileError => (BulkWriteOutcome)new EngineValidationFailure(compileError.Message),
                CompiledWhere => (BulkWriteOutcome)new StorageFailure("Filter compilation ended in an inconsistent state."),
            };
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        List<(string Name, object? Value)> parameters = [.. clause.Parameters, ("@bulkLimit", MaxBulkDocuments + 1)];
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT t0.id FROM {table} t0 WHERE ({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;",
            parameters,
            static reader => reader.GetString(0),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<string> ids when ids.Count > MaxBulkDocuments =>
                (BulkWriteOutcome)new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."),
            IReadOnlyList<string> ids => (BulkSelectOutcome)ids,
            SqliteBusy b => (BulkWriteOutcome)StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => (BulkWriteOutcome)new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<BulkWriteOutcome> ApplyBulkUpdateLockedAsync(
        string databaseKey,
        string collectionName,
        FilterNode where,
        IReadOnlyList<string> candidates,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunBulkUpdateOnConnectionAsync(conn, databaseKey, collectionName, where, candidates, patch, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<BulkWriteOutcome> ApplyBulkDeleteLockedAsync(
        string databaseKey,
        string collectionName,
        FilterNode where,
        IReadOnlyList<string> candidates,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunBulkDeleteOnConnectionAsync(conn, databaseKey, collectionName, where, candidates, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<BulkWriteOutcome> RunBulkUpdateOnConnectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        FilterNode where,
        IReadOnlyList<string> candidates,
        JsonElement patch,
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
                token => ApplyBulkUpdateInTxAsync(conn, tx, slot, catalog, compiled, clause, candidates, patch, token),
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

    private async ValueTask<BulkApplied> ApplyBulkUpdateInTxAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        CompiledWhere clause,
        IReadOnlyList<string> candidates,
        JsonElement patch,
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

        return compiled.Schema.Mode == CollectionMode.Schemaless || needReinstate || compiled.HasRealFields
            ? await RunBulkPerRowUpdateAsync(conn, tx, slot, catalog, compiled, clause, candidates, patch, cancellationToken).ConfigureAwait(false)
            : await RunBulkTypedUpdateStreamAsync(conn, tx, compiled, clause, candidates, patch, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<BulkApplied> RunBulkTypedUpdateStreamAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CompiledCollection compiled,
        CompiledWhere clause,
        IReadOnlyList<string> candidates,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var schema = compiled.Schema;
        var fields = schema.Fields;
        var fieldCount = fields.Count;
        var isHybrid = schema.Mode == CollectionMode.Hybrid;

        if (fieldCount <= CompiledCollection.MaxSqlJsonObjectFields && CheckPayloadText(patch) is null)
        {
            var preCompiled = CompileBulkPatch(compiled, patch);
            if (preCompiled is CompiledBulkPatch fastPatch
                && CheckPatchedTypedText(compiled, fastPatch) is null
                && !fastPatch.TouchesExtras
                && (!fastPatch.TouchesSearchable || !compiled.HasSearchableFields))
            {
                return RunBulkTypedUpdateFastJson(conn, compiled, clause, candidates, fastPatch, cancellationToken);
            }
        }

        var encodedFieldNames = compiled.EncodedFieldNames;
        var extraOrdinal = 3 + fieldCount;
        var rowidOrdinal = compiled.SelectColumnCount;

        CompiledBulkPatch? compiledPatch = null;
        PatchedColumn?[]? patchedByIndex = null;
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        var written = new List<string>(128);
        var rowids = new List<long>(128);
        var pending = new List<PendingOp>(128);
        List<string>? extraJsons = null;
        List<BulkFtsChange>? ftsChanges = null;
        var buffer = EngineJson.AcquireBuffer();
        var db = SqliteRaw.GetHandle(conn);
        var selectSql = $"SELECT {compiled.SelectColumnsT0}, t0.rowid, {QueryCompiler.NextUpdatedAtSql("@_now")} FROM {compiled.QuotedTable} t0 WHERE t0.id IN (SELECT value FROM json_each(@bulkIds)) AND ({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;";
        if (SqliteRaw.Prepare(db, selectSql, out var selectStmt) is { } selectPrepErr)
        {
            EngineJson.ReleaseBuffer(buffer);
            return new BulkApplied(MapBulkWriteError(selectPrepErr), []);
        }

        try
        {
            SqliteRaw.BindNamedParameters(selectStmt, clause.Parameters);
            raw.sqlite3_bind_text(selectStmt, raw.sqlite3_bind_parameter_index(selectStmt, "@_now"), now);
            var idsIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@bulkIds");
            if (idsIdx > 0)
            {
                raw.sqlite3_bind_text(selectStmt, idsIdx, JsonSerializer.Serialize(candidates, EngineJson.Options));
            }
            var limitIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@bulkLimit");
            if (limitIdx > 0)
            {
                raw.sqlite3_bind_int64(selectStmt, limitIdx, MaxBulkDocuments + 1);
            }

            using var writer = new Utf8JsonWriter(buffer, EngineJson.FastWriterOptions);
            int rc;
            while ((rc = raw.sqlite3_step(selectStmt)) == raw.SQLITE_ROW)
            {
                if (written.Count >= MaxBulkDocuments)
                {
                    return new BulkApplied(new EngineValidationFailure($"The filter matches more than {MaxBulkDocuments} documents; narrow it and repeat."), []);
                }

                var idSpan = raw.sqlite3_column_blob(selectStmt, 0);
                var id = Encoding.UTF8.GetString(idSpan);
                if (compiledPatch is null)
                {
                    if (CheckPayloadText(patch) is { } badText)
                    {
                        return new BulkApplied(new EngineValidationFailure($"Document '{id}': {badText.Message}"), []);
                    }

                    var patchOutcome = CompileBulkPatch(compiled, patch);
                    switch (patchOutcome)
                    {
                        case EngineValidationFailure invalid:
                            return new BulkApplied(new EngineValidationFailure($"Document '{id}': {invalid.Message}"), []);
                        case CompiledBulkPatch p when CheckPatchedTypedText(compiled, p) is { } nul:
                            return new BulkApplied(new EngineValidationFailure($"Document '{id}': {nul.Message}"), []);
                        case CompiledBulkPatch p:
                            compiledPatch = p;
                            break;
                    }

                    var activePatch = compiledPatch!;
                    patchedByIndex = new PatchedColumn?[fieldCount];
                    for (var c = 0; c < activePatch.TypedColumns.Count; c++)
                    {
                        var col = activePatch.TypedColumns[c];
                        if (compiled.FieldIndexMap.TryGetValue(col.Name, out var fIdx))
                        {
                            patchedByIndex[fIdx] = col;
                        }
                    }

                    if (activePatch.TouchesExtras)
                    {
                        extraJsons = new List<string>(128);
                    }
                    if (activePatch.TouchesSearchable && compiled.HasSearchableFields)
                    {
                        ftsChanges = new List<BulkFtsChange>(128);
                    }
                }

                var currentPatch = compiledPatch!;
                var createdAtSpan = raw.sqlite3_column_blob(selectStmt, 1);
                var rowid = raw.sqlite3_column_int64(selectStmt, rowidOrdinal);

                var extraSpan = isHybrid ? raw.sqlite3_column_blob(selectStmt, extraOrdinal) : default;
                var hasExistingExtras = isHybrid && !DocumentCodec.IsEmptyJsonObject(extraSpan);
                Dictionary<string, JsonElement>? existingExtras = null;
                Dictionary<string, JsonElement>? updatedExtras = null;

                if (isHybrid && (currentPatch.TouchesExtras || (hasExistingExtras && ftsChanges is not null)))
                {
                    if (hasExistingExtras)
                    {
                        existingExtras = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                        DocumentCodec.MergeJsonObjectUtf8(extraSpan, existingExtras, overwrite: true);
                    }

                    if (currentPatch.TouchesExtras)
                    {
                        updatedExtras = existingExtras is not null
                            ? new Dictionary<string, JsonElement>(existingExtras, StringComparer.Ordinal)
                            : new Dictionary<string, JsonElement>(currentPatch.ExtraSets.Count, StringComparer.Ordinal);
                        foreach (var kvp in currentPatch.ExtraSets)
                        {
                            updatedExtras[kvp.Key] = kvp.Value;
                        }
                        foreach (var removedKey in currentPatch.ExtraUnsets)
                        {
                            updatedExtras.Remove(removedKey);
                        }

                        extraJsons!.Add(updatedExtras.Count == 0 ? "{}" : EngineJson.SerializeObject(updatedExtras));
                    }
                }

                buffer.ResetWrittenCount();
                writer.Reset(buffer);
                writer.WriteStartObject();
                writer.WriteString("id"u8, idSpan);
                writer.WriteString("createdAt"u8, createdAtSpan);
                var updatedAtSpan = raw.sqlite3_column_blob(selectStmt, rowidOrdinal + 1);
                writer.WriteString("updatedAt"u8, updatedAtSpan);
                writer.WritePropertyName("data"u8);
                writer.Flush();
                var dataStart = buffer.WrittenCount;
                writer.WriteStartObject();

                for (var c = 0; c < fieldCount; c++)
                {
                    writer.WritePropertyName(encodedFieldNames[c]);
                    if (patchedByIndex![c] is { } patchedCol)
                    {
                        patchedCol.Element.WriteTo(writer);
                    }
                    else
                    {
                        WriteRawFieldValue(writer, fields[c].Type, selectStmt, 3 + c);
                    }
                }

                if (currentPatch.TouchesExtras)
                {
                    if (updatedExtras is not null)
                    {
                        foreach (var kvp in updatedExtras)
                        {
                            if (!compiled.FieldMap.ContainsKey(kvp.Key))
                            {
                                writer.WritePropertyName(kvp.Key);
                                kvp.Value.WriteTo(writer);
                            }
                        }
                    }
                }
                else if (hasExistingExtras)
                {
                    WriteRawExtraProperties(writer, extraSpan, compiled.FieldMap, whitelist: null);
                }

                writer.WriteEndObject();
                writer.Flush();
                var dataEnd = buffer.WrittenCount;
                writer.WriteEndObject();
                writer.Flush();

                var snapshotJson = Encoding.UTF8.GetString(buffer.WrittenSpan);
                var dataBytes = dataEnd - dataStart;
                if (dataBytes > _maxDocumentBytes)
                {
                    var createdAtText = Encoding.UTF8.GetString(createdAtSpan);
                    var valueBytes = EngineJson.DocumentValueBytes(id, createdAtText, Encoding.UTF8.GetString(updatedAtSpan), new DocumentSnapshotJson(snapshotJson, dataBytes));
                    if (valueBytes > _maxDocumentBytes)
                    {
                        return new BulkApplied(new EngineValidationFailure($"Document '{id}': Document is {valueBytes} bytes; the maximum is {_maxDocumentBytes} bytes."), []);
                    }
                }

                if (ftsChanges is not null)
                {
                    var oldText = ComputeRawSearchText(fields, selectStmt, existingExtras, patchedByIndex: null);
                    var newText = ComputeRawSearchText(fields, selectStmt, currentPatch.TouchesExtras ? updatedExtras : existingExtras, patchedByIndex);
                    if (!string.Equals(oldText, newText, StringComparison.Ordinal))
                    {
                        ftsChanges.Add(new BulkFtsChange(rowid, id, newText));
                    }
                }

                written.Add(id);
                rowids.Add(rowid);
                pending.Add(new PendingOp(OpLogKinds.DocumentUpdate, schema.Name, id, snapshotJson));
            }

            if (rc != raw.SQLITE_DONE)
            {
                return new BulkApplied(MapBulkWriteError(SqliteRaw.MapError(db, rc)), []);
            }
        }
        finally
        {
            selectStmt.Dispose();
            EngineJson.ReleaseBuffer(buffer);
        }

        if (written.Count == 0 || compiledPatch is null)
        {
            return new BulkApplied(new BulkWriteResponse(0, 0, []), []);
        }

        if (!compiledPatch.TouchesExtras)
        {
            var batchErr = ExecuteBulkUpdateSetBased(db, compiled, compiledPatch, now, rowids, cancellationToken);
            if (batchErr is { } failed)
            {
                return new BulkApplied(MapBulkWriteError(failed), []);
            }
        }
        else
        {
            var perRowErr = ExecuteBulkUpdatePerRow(db, compiled, compiledPatch, now, written, extraJsons!, cancellationToken);
            if (perRowErr is { } failed)
            {
                return new BulkApplied(failed, []);
            }
        }

        if (ftsChanges is { Count: > 0 })
        {
            var ftsErr = ApplyBulkFtsChanges(db, compiled, ftsChanges);
            if (ftsErr is { } failed)
            {
                return new BulkApplied(MapBulkWriteError(failed), []);
            }
        }

        _ = tx;
        return new BulkApplied(new BulkWriteResponse(written.Count, written.Count, written), pending);
    }

    private static SqliteWriteOutcome? ExecuteBulkUpdateSetBased(
        sqlite3 db,
        CompiledCollection compiled,
        CompiledBulkPatch compiledPatch,
        string now,
        List<long> rowids,
        CancellationToken cancellationToken)
    {
        var typedCols = compiledPatch.TypedColumns;
        var setBuilder = new StringBuilder("_updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?1"));
        for (var c = 0; c < typedCols.Count; c++)
        {
            setBuilder.Append(", ").Append(typedCols[c].QuotedColumn).Append(" = ?").Append(c + 2);
        }
        var prefix = $"UPDATE {compiled.QuotedTable} SET {setBuilder} WHERE rowid IN (";
        var idParamStart = typedCols.Count + 2;

        for (var offset = 0; offset < rowids.Count; offset += UpdateBatchChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(UpdateBatchChunkSize, rowids.Count - offset);
            var sql = new StringBuilder(prefix.Length + (count * 6) + 3);
            sql.Append(prefix);
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    sql.Append(',');
                }
                sql.Append('?').Append(idParamStart + i);
            }
            sql.Append(");");

            if (SqliteRaw.Prepare(db, sql.ToString(), out var stmt) is { } prepErr)
            {
                return prepErr;
            }

            try
            {
                raw.sqlite3_bind_text(stmt, 1, now);
                for (var c = 0; c < typedCols.Count; c++)
                {
                    SqliteRaw.BindValue(stmt, c + 2, typedCols[c].SqlValue);
                }
                for (var i = 0; i < count; i++)
                {
                    raw.sqlite3_bind_int64(stmt, idParamStart + i, rowids[offset + i]);
                }

                if (SqliteRaw.StepDone(db, stmt) is { } stepErr)
                {
                    return stepErr;
                }
            }
            finally
            {
                stmt.Dispose();
            }
        }

        return null;
    }

    private static BulkWriteOutcome? ExecuteBulkUpdatePerRow(
        sqlite3 db,
        CompiledCollection compiled,
        CompiledBulkPatch compiledPatch,
        string now,
        List<string> ids,
        List<string> extraJsons,
        CancellationToken cancellationToken)
    {
        var typedCols = compiledPatch.TypedColumns;
        var setSql = new StringBuilder("_updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?2"));
        var paramIdx = 3;
        for (var c = 0; c < typedCols.Count; c++)
        {
            setSql.Append(", ").Append(typedCols[c].QuotedColumn).Append(" = ?").Append(paramIdx++);
        }
        var extraParamIdx = paramIdx;
        setSql.Append(", _extra = ?").Append(paramIdx);

        var sql = $"UPDATE {compiled.QuotedTable} SET {setSql} WHERE id = ?1;";
        if (SqliteRaw.Prepare(db, sql, out var stmt) is { } prepErr)
        {
            return MapBulkWriteError(prepErr);
        }

        try
        {
            raw.sqlite3_bind_text(stmt, 2, now);
            for (var c = 0; c < typedCols.Count; c++)
            {
                SqliteRaw.BindValue(stmt, c + 3, typedCols[c].SqlValue);
            }

            for (var i = 0; i < ids.Count; i++)
            {
                if ((i & 31) == 0 && i > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                raw.sqlite3_bind_text(stmt, 1, ids[i]);
                raw.sqlite3_bind_text(stmt, extraParamIdx, extraJsons[i]);
                if (SqliteRaw.StepDone(db, stmt) is { } stepErr)
                {
                    return MapBulkWriteError(stepErr);
                }

                raw.sqlite3_reset(stmt);
            }
        }
        finally
        {
            stmt.Dispose();
        }

        return null;
    }

    private async ValueTask<BulkApplied> RunBulkPerRowUpdateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        CompiledWhere clause,
        IReadOnlyList<string> candidates,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        var rowidOrdinal = compiled.SelectColumnCount;
        List<(string Name, object? Value)> selectParams =
        [
            .. clause.Parameters,
            ("@bulkLimit", MaxBulkDocuments + 1),
            ("@bulkIds", JsonSerializer.Serialize(candidates, EngineJson.Options)),
        ];
        var selected = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {compiled.SelectColumnsT0}, t0.rowid FROM {compiled.QuotedTable} t0 WHERE t0.id IN (SELECT value FROM json_each(@bulkIds)) AND ({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;",
            selectParams,
            reader => new BulkRow(DocumentCodec.ReadRow(compiled.Schema, reader), reader.GetInt64(rowidOrdinal)),
            cancellationToken).ConfigureAwait(false);

        var rows = selected switch
        {
            IReadOnlyList<BulkRow> found => found,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (rows is null)
        {
            return selected switch
            {
                SqliteBusy b => new BulkApplied(StorageFailure.Busy(b.Detail), []),
                SqliteStorageFailure f => new BulkApplied(new StorageFailure(f.Detail), []),
                IReadOnlyList<BulkRow> => new BulkApplied(new StorageFailure("Bulk update selection failed."), []),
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

        var pending = new List<PendingOp>(rows.Count);
        var written = new List<string>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var id = rows[i].Doc.Id;
            var outcome = await ExecuteUpdateWithExistingAsync(conn, tx, slot, catalog, compiled, id, patch, partial: true, rows[i].Doc, cancellationToken).ConfigureAwait(false);
            switch (outcome)
            {
                case StoredDocument doc:
                    BulkApplied? refused = DocumentWriteOp(OpLogKinds.DocumentUpdate, compiled.Schema.Name, doc) switch
                    {
                        PendingOp op => KeepBulkWrite(pending, written, op, doc.Id),
                        EngineValidationFailure tooLarge => new BulkApplied(new EngineValidationFailure($"Document '{id}': {tooLarge.Message}"), []),
                    };
                    if (refused is { } stop)
                    {
                        return stop;
                    }

                    break;
                case DocumentNotFound:
                    break;
                case CollectionNotFound nf:
                    return new BulkApplied(nf, []);
                case EngineValidationFailure v:
                    return new BulkApplied(new EngineValidationFailure($"Document '{id}': {v.Message}"), []);
                case UniqueConstraintFailure u:
                    return new BulkApplied(u, []);
                case ForeignKeyFailure fk:
                    return new BulkApplied(fk, []);
                case StorageFailure f:
                    return new BulkApplied(f, []);
            }
        }

        return new BulkApplied(new BulkWriteResponse(rows.Count, written.Count, written), pending);
    }

    private static BulkApplied? KeepBulkWrite(List<PendingOp> pending, List<string> written, PendingOp op, string id)
    {
        pending.Add(op);
        written.Add(id);
        return null;
    }
}
