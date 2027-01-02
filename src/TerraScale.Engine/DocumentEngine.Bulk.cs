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

public readonly record struct BulkWriteLimitExceeded;

public readonly union BulkWriteOutcome(
    BulkWriteResponse,
    BulkWriteLimitExceeded,
    CollectionNotFound,
    EngineValidationFailure,
    UniqueConstraintFailure,
    ForeignKeyFailure,
    StorageFailure);

public sealed partial class DocumentEngine
{
    public const int MaxBulkDocuments = 1000;

    private const int UpdateBatchChunkSize = 500;

    private readonly record struct BulkApplied(BulkWriteOutcome Outcome, List<PendingOp> Ops);

    public ValueTask<BulkWriteOutcome> UpdateManyAsync(string databaseKey, string collectionName, BulkUpdateRequest request, CancellationToken cancellationToken = default) =>
        UpdateManyAsync(databaseKey, collectionName, request, null, cancellationToken);

    private async ValueTask<BulkWriteOutcome> UpdateManyCoreAsync(string databaseKey, string collectionName, BulkUpdateRequest request, Func<int, bool>? tryReserve, CancellationToken cancellationToken)
    {
        if (request?.Where is null) { return new EngineValidationFailure("Bulk update requires a 'where' filter."); }
        if (request.Set is not { ValueKind: JsonValueKind.Object } patch) { return new EngineValidationFailure("Bulk update requires a 'set' object."); }
        if (!Identifiers.IsValidName(collectionName)) { return new CollectionNotFound(collectionName ?? string.Empty); }
        return await ApplyBulkUpdateLockedAsync(databaseKey, collectionName, request.Where, patch, tryReserve, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<BulkWriteOutcome> DeleteManyAsync(string databaseKey, string collectionName, BulkDeleteRequest request, CancellationToken cancellationToken = default) =>
        DeleteManyAsync(databaseKey, collectionName, request, null, cancellationToken);

    private async ValueTask<BulkWriteOutcome> DeleteManyCoreAsync(string databaseKey, string collectionName, BulkDeleteRequest request, Func<int, bool>? tryReserve, CancellationToken cancellationToken)
    {
        if (request?.Where is null) { return new EngineValidationFailure("Bulk delete requires a 'where' filter."); }
        if (!Identifiers.IsValidName(collectionName)) { return new CollectionNotFound(collectionName ?? string.Empty); }
        return await ApplyBulkDeleteLockedAsync(databaseKey, collectionName, request.Where, tryReserve, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<BulkWriteOutcome> ApplyBulkUpdateLockedAsync(
        string databaseKey,
        string collectionName,
        FilterNode where,
        JsonElement patch,
        Func<int, bool>? tryReserve,
        CancellationToken cancellationToken)
    {
        var deferredCommits = default(DeferredCommitBuffer);
        BulkWriteOutcome? rawOutcome = null;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested && _hot.TryEnterReader(databaseKey) is { } slot)
            {
                try
                {
                    if (TryBulkUpdateRawWithSlot(slot, databaseKey, collectionName, where, patch, tryReserve, ref deferredCommits, cancellationToken, out var fastOutcome))
                    {
                        rawOutcome = fastOutcome;
                    }
                }
                finally { slot.ExitReader(); }
            }

            if (rawOutcome is null)
            {
                if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
                {
                    using (hot)
                    {
                        rawOutcome = await RunBulkUpdateOnConnectionAsync(hot.Connection, databaseKey, collectionName, where, patch, tryReserve, cancellationToken, disposeConnection: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                    rawOutcome = openOutcome switch
                    {
                        DatabaseAbsent => new CollectionNotFound(collectionName),
                        SqliteConnection conn => await RunBulkUpdateOnConnectionAsync(conn, databaseKey, collectionName, where, patch, tryReserve, cancellationToken, disposeConnection: true).ConfigureAwait(false),
                        SqliteBusy b => StorageFailure.Busy(b.Detail),
                        SqliteStorageFailure f => new StorageFailure(f.Detail),
                    };
                }
            }
        }

        FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
        return rawOutcome.Value;
    }

    private async ValueTask<BulkWriteOutcome> ApplyBulkDeleteLockedAsync(
        string databaseKey,
        string collectionName,
        FilterNode where,
        Func<int, bool>? tryReserve,
        CancellationToken cancellationToken)
    {
        var deferredCommits = default(DeferredCommitBuffer);
        BulkWriteOutcome? rawOutcome = null;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested && _hot.TryEnterReader(databaseKey) is { } slot)
            {
                try
                {
                    if (TryBulkDeleteRawWithSlot(slot, databaseKey, collectionName, where, tryReserve, ref deferredCommits, cancellationToken, out var fastOutcome))
                    {
                        rawOutcome = fastOutcome;
                    }
                }
                finally { slot.ExitReader(); }
            }

            if (rawOutcome is null)
            {
                if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
                {
                    using (hot)
                    {
                        rawOutcome = await RunBulkDeleteOnConnectionAsync(hot.Connection, databaseKey, collectionName, where, tryReserve, cancellationToken, disposeConnection: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                    rawOutcome = openOutcome switch
                    {
                        DatabaseAbsent => new CollectionNotFound(collectionName),
                        SqliteConnection conn => await RunBulkDeleteOnConnectionAsync(conn, databaseKey, collectionName, where, tryReserve, cancellationToken, disposeConnection: true).ConfigureAwait(false),
                        SqliteBusy b => StorageFailure.Busy(b.Detail),
                        SqliteStorageFailure f => new StorageFailure(f.Detail),
                    };
                }
            }
        }

        FlushDeferredLocalCommits(databaseKey, ref deferredCommits);
        return rawOutcome.Value;
    }

    private bool TryBulkUpdateRawWithSlot(
        DbLeaseSlot slot,
        string databaseKey,
        string collectionName,
        FilterNode where,
        JsonElement patch,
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

        if (ValidateBulkPatch(compiled, patch, out var preCompiled) is { } patchError) { outcome = patchError; return true; }
        if (preCompiled is null || (compiled.HasUniqueGroups && slot.DisplacedUniquesState != 1)) { outcome = default; return false; }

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
                    var applied = RunBulkTypedUpdateRaw(db, state, databaseKey, compiled, clause, preCompiled, out var utcNow, cancellationToken);
                    if (hasDeadline && EndFastDeadline(state)) { hasDeadline = false; outcome = StorageFailure.WriteTimedOut(SqliteAdapter.ReadCommandTimeout); return true; }
                    if (applied.Outcome is not BulkWriteResponse response) { outcome = applied.Outcome; return true; }
                    if (applied.Ops.Count == 0) { outcome = response; return true; }
                    if (tryReserve is not null && !tryReserve(response.Affected)) { outcome = new BulkWriteLimitExceeded(); return true; }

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

    private static EngineValidationFailure? ValidateBulkPatch(CompiledCollection compiled, JsonElement patch, out CompiledBulkPatch? preCompiled)
    {
        preCompiled = null;
        if (CheckPayloadText(patch) is { } badText) { return badText; }
        if (compiled.Schema.Mode == CollectionMode.Schemaless)
        {
            if (!DocumentCodec.AllNumbersFinite(patch, 0)) { return new EngineValidationFailure("Document payload contains a non-finite number."); }
            List<string>? unsetKeys = null;
            HashSet<string>? explicitKeys = null;
            foreach (var prop in patch.EnumerateObject())
            {
                if (prop.Name == "id")
                {
                    if (prop.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) { return new EngineValidationFailure("Document field 'id' must be a string."); }
                    continue;
                }
                if (prop.Name is "createdAt" or "updatedAt") { continue; }
                if (prop.Name == DocumentCodec.UnsetKey)
                {
                    var unset = DocumentCodec.ReadUnset(prop.Value);
                    if (unset.Error is { } err) { return new EngineValidationFailure(err.Message); }
                    unsetKeys = unset.Keys;
                    continue;
                }
                (explicitKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(prop.Name);
            }
            if (unsetKeys is not null && explicitKeys is not null)
            {
                for (var i = 0; i < unsetKeys.Count; i++)
                {
                    if (explicitKeys.Contains(unsetKeys[i])) { return new EngineValidationFailure($"Field '{unsetKeys[i]}' cannot be both set and included in '{DocumentCodec.UnsetKey}' in the same patch."); }
                }
            }
            return null;
        }

        return CompileBulkPatch(compiled, patch) switch
        {
            EngineValidationFailure invalid => invalid,
            CompiledBulkPatch p when CheckPatchedTypedText(compiled, p) is { } nul => nul,
            CompiledBulkPatch p => StoreCompiledPatch(p, out preCompiled),
        };
    }

    private static EngineValidationFailure? StoreCompiledPatch(CompiledBulkPatch patch, out CompiledBulkPatch? target)
    {
        target = patch;
        return null;
    }

    private async ValueTask<BulkWriteOutcome> RunBulkUpdateOnConnectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        FilterNode where,
        JsonElement patch,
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

            if (ValidateBulkPatch(compiled, patch, out var preCompiled) is { } patchError) { return patchError; }
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused)) { return refused; }

            var slot = _hot.Peek(databaseKey);
            await using var tx = opened;

            var applied = await WithinDeadlineAsync(
                conn,
                SqliteAdapter.ReadCommandTimeout,
                token => SelectAndApplyBulkUpdateAsync(conn, tx, slot, databaseKey, catalog, compiled, clause, patch, preCompiled, token),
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

    private async ValueTask<BulkApplied> SelectAndApplyBulkUpdateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        CompiledWhere clause,
        JsonElement patch,
        CompiledBulkPatch? preCompiled,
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

        if (preCompiled is not null && !needReinstate)
        {
            var db = SqliteRaw.GetHandle(conn);
            return RunBulkTypedUpdateRaw(db, SqliteAdapter.GetPooledHandleState(db), databaseKey, compiled, clause, preCompiled, out _, cancellationToken);
        }

        return await RunBulkPerRowUpdateAsync(conn, tx, slot, databaseKey, catalog, compiled, clause, patch, cancellationToken).ConfigureAwait(false);
    }

    private BulkApplied RunBulkTypedUpdateRaw(
        sqlite3 db,
        RawHandleState? state,
        string databaseKey,
        CompiledCollection compiled,
        CompiledWhere clause,
        CompiledBulkPatch compiledPatch,
        out DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureDictionariesLoadedRaw(db, databaseKey);

        var schema = compiled.Schema;
        var fields = schema.Fields;
        var fieldCount = fields.Count;
        var isHybrid = schema.Mode == CollectionMode.Hybrid;

        if (!compiled.HasRealFields
            && fieldCount <= CompiledCollection.MaxSqlJsonObjectFields
            && !compiledPatch.TouchesExtras
            && (!compiledPatch.TouchesSearchable || !compiled.HasFtsTable || !compiled.HasSearchableFields))
        {
            return RunBulkTypedUpdateFastJson(db, state, databaseKey, compiled, clause, compiledPatch, out utcNow, cancellationToken);
        }

        var encodedFieldNames = compiled.EncodedFieldNames;
        var extraOrdinal = 3 + fieldCount;
        var rowidOrdinal = compiled.SelectColumnCount;
        var patchedByIndex = new PatchedColumn?[fieldCount];
        for (var c = 0; c < compiledPatch.TypedColumns.Count; c++)
        {
            var col = compiledPatch.TypedColumns[c];
            if (compiled.FieldIndexMap.TryGetValue(col.Name, out var fIdx)) { patchedByIndex[fIdx] = col; }
        }

        utcNow = NextWriteTimestamp(databaseKey, db);
        var now = QueryCompiler.FormatTimestamp(utcNow);
        Span<byte> nowBuf = stackalloc byte[28];
        var nowUtf8 = nowBuf[..StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(utcNow, nowBuf)];
        var maxUpdatedTicks = utcNow.UtcTicks;

        var written = new List<string>(64);
        var rowids = new List<long>(64);
        var pending = new List<PendingOp>(64);
        var extraJsons = compiledPatch.TouchesExtras ? new List<string>(64) : null;
        var ftsChanges = compiledPatch.TouchesSearchable && compiled.HasFtsTable && compiled.HasSearchableFields ? new List<BulkFtsChange>(64) : null;
        var buffer = EngineJson.AcquireBuffer();
        var selectSql = $"SELECT {compiled.SelectColumnsT0}, t0.rowid, {QueryCompiler.NextUpdatedAtSql("@_now")} FROM {compiled.QuotedTable} t0 WHERE ({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;";
        if (SqliteRaw.Prepare(db, selectSql, out var selectStmt) is { } selectPrepErr)
        {
            EngineJson.ReleaseBuffer(buffer);
            return new BulkApplied(MapBulkWriteError(selectPrepErr), []);
        }

        try
        {
            SqliteRaw.BindNamedParameters(selectStmt, clause.Parameters);
            var nowIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@_now");
            if (nowIdx > 0) { raw.sqlite3_bind_text(selectStmt, nowIdx, now); }
            var limitIdx = raw.sqlite3_bind_parameter_index(selectStmt, "@bulkLimit");
            if (limitIdx > 0) { raw.sqlite3_bind_int64(selectStmt, limitIdx, MaxBulkDocuments + 1); }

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
                var createdAtSpan = raw.sqlite3_column_blob(selectStmt, 1);
                var rowid = raw.sqlite3_column_int64(selectStmt, rowidOrdinal);

                var extraSpan = isHybrid ? DocumentCodec.DecodeColJson(selectStmt, 0, extraOrdinal, out _) : default;
                var hasExistingExtras = isHybrid && !DocumentCodec.IsEmptyJsonObject(extraSpan);
                Dictionary<string, JsonElement>? existingExtras = null;
                Dictionary<string, JsonElement>? updatedExtras = null;

                if (isHybrid && (compiledPatch.TouchesExtras || (hasExistingExtras && ftsChanges is not null)))
                {
                    if (hasExistingExtras)
                    {
                        existingExtras = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                        DocumentCodec.MergeJsonObjectUtf8(extraSpan, existingExtras, overwrite: true);
                    }

                    if (compiledPatch.TouchesExtras)
                    {
                        updatedExtras = existingExtras is not null
                            ? new Dictionary<string, JsonElement>(existingExtras, StringComparer.Ordinal)
                            : new Dictionary<string, JsonElement>(compiledPatch.ExtraSets.Count, StringComparer.Ordinal);
                        foreach (var kvp in compiledPatch.ExtraSets) { updatedExtras[kvp.Key] = kvp.Value; }
                        foreach (var removedKey in compiledPatch.ExtraUnsets) { updatedExtras.Remove(removedKey); }
                        extraJsons!.Add(updatedExtras.Count == 0 ? "{}" : EngineJson.SerializeObject(updatedExtras));
                    }
                }

                buffer.ResetWrittenCount();
                writer.Reset(buffer);
                writer.WriteStartObject();
                writer.WriteString("id"u8, idSpan);
                writer.WriteString("createdAt"u8, createdAtSpan);
                var updatedAtSpan = raw.sqlite3_column_blob(selectStmt, rowidOrdinal + 1);
                if (!updatedAtSpan.SequenceEqual(nowUtf8))
                {
                    var ticks = QueryCompiler.ParseTimestampUtf8(updatedAtSpan).UtcTicks;
                    if (ticks > maxUpdatedTicks) { maxUpdatedTicks = ticks; }
                }
                writer.WriteString("updatedAt"u8, updatedAtSpan);
                writer.WritePropertyName("data"u8);
                writer.Flush();
                var dataStart = buffer.WrittenCount;
                writer.WriteStartObject();

                for (var c = 0; c < fieldCount; c++)
                {
                    writer.WritePropertyName(encodedFieldNames[c]);
                    if (patchedByIndex[c] is { } patchedCol) { patchedCol.Element.WriteTo(writer); }
                    else { WriteRawFieldValue(writer, fields[c].Type, selectStmt, 3 + c); }
                }

                if (compiledPatch.TouchesExtras)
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
                    var indexExtra = compiled.IndexExtraForSearch && compiled.Schema.SearchUndeclared != false;
                    var oldText = ComputeRawSearchText(fields, selectStmt, existingExtras, patchedByIndex: null, indexExtra);
                    var newText = ComputeRawSearchText(fields, selectStmt, compiledPatch.TouchesExtras ? updatedExtras : existingExtras, patchedByIndex, indexExtra);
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

        if (written.Count == 0) { return new BulkApplied(new BulkWriteResponse(0, 0, []), []); }

        if (!compiledPatch.TouchesExtras)
        {
            if (ExecuteBulkUpdateSetBased(db, databaseKey, compiled, compiledPatch, now, rowids, cancellationToken) is { } failed)
            {
                return new BulkApplied(MapBulkWriteError(failed), []);
            }
        }
        else if (ExecuteBulkUpdatePerRow(db, databaseKey, compiled, compiledPatch, now, written, extraJsons!, cancellationToken) is { } failed)
        {
            return new BulkApplied(failed, []);
        }

        if (ftsChanges is { Count: > 0 } && ApplyBulkFtsChanges(db, compiled, ftsChanges) is { } ftsFailed)
        {
            return new BulkApplied(MapBulkWriteError(ftsFailed), []);
        }

        if (maxUpdatedTicks > utcNow.UtcTicks) { ObserveWriteTimestamp(databaseKey, new DateTimeOffset(maxUpdatedTicks, TimeSpan.Zero)); }
        _ = state;
        return new BulkApplied(new BulkWriteResponse(written.Count, written.Count, written), pending);
    }

    private SqliteWriteOutcome? ExecuteBulkUpdateSetBased(
        sqlite3 db, string databaseKey, CompiledCollection compiled, CompiledBulkPatch compiledPatch, string now, List<long> rowids, CancellationToken cancellationToken)
    {
        var compact = CompactStorageEnabled;
        var dictId = compact ? GetCollectionDictIdRaw(db, databaseKey, compiled) : 0UL;
        var typedCols = compiledPatch.TypedColumns;
        var setBuilder = new StringBuilder("_updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?1"));
        for (var c = 0; c < typedCols.Count; c++) { setBuilder.Append(", ").Append(typedCols[c].QuotedColumn).Append(" = ?").Append(c + 2); }
        var prefix = $"UPDATE {compiled.QuotedTable} SET {setBuilder} WHERE rowid IN (";
        var idParamStart = typedCols.Count + 2;

        for (var offset = 0; offset < rowids.Count; offset += UpdateBatchChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(UpdateBatchChunkSize, rowids.Count - offset);
            var sql = new StringBuilder(prefix.Length + (count * 6) + 3);
            sql.Append(prefix);
            for (var i = 0; i < count; i++) { if (i > 0) { sql.Append(','); } sql.Append('?').Append(idParamStart + i); }
            sql.Append(");");

            if (SqliteRaw.Prepare(db, sql.ToString(), out var stmt) is { } prepErr) { return prepErr; }
            try
            {
                raw.sqlite3_bind_text(stmt, 1, now);
                for (var c = 0; c < typedCols.Count; c++) { BindPatchedColumnValue(stmt, c + 2, compiled, typedCols[c], compact, dictId); }
                for (var i = 0; i < count; i++) { raw.sqlite3_bind_int64(stmt, idParamStart + i, rowids[offset + i]); }
                if (SqliteRaw.StepDone(db, stmt) is { } stepErr) { return stepErr; }
            }
            finally { stmt.Dispose(); }
        }
        return null;
    }

    private BulkWriteOutcome? ExecuteBulkUpdatePerRow(
        sqlite3 db, string databaseKey, CompiledCollection compiled, CompiledBulkPatch compiledPatch, string now, List<string> ids, List<string> extraJsons, CancellationToken cancellationToken)
    {
        var compact = CompactStorageEnabled;
        var dictId = compact ? GetCollectionDictIdRaw(db, databaseKey, compiled) : 0UL;
        var allowCompactExtra = compact && !compiled.HasLegacyExpressionIndexOnColumn("_extra");
        var typedCols = compiledPatch.TypedColumns;
        var setSql = new StringBuilder("_updated_at = ").Append(QueryCompiler.NextUpdatedAtSql("?2"));
        var paramIdx = 3;
        for (var c = 0; c < typedCols.Count; c++) { setSql.Append(", ").Append(typedCols[c].QuotedColumn).Append(" = ?").Append(paramIdx++); }
        var extraParamIdx = paramIdx;
        setSql.Append(", _extra = ?").Append(paramIdx);

        if (SqliteRaw.Prepare(db, $"UPDATE {compiled.QuotedTable} SET {setSql} WHERE id = ?1;", out var stmt) is { } prepErr) { return MapBulkWriteError(prepErr); }
        try
        {
            raw.sqlite3_bind_text(stmt, 2, now);
            for (var c = 0; c < typedCols.Count; c++) { BindPatchedColumnValue(stmt, c + 3, compiled, typedCols[c], compact, dictId); }
            for (var i = 0; i < ids.Count; i++)
            {
                if ((i & 31) == 0 && i > 0) { cancellationToken.ThrowIfCancellationRequested(); }
                raw.sqlite3_bind_text(stmt, 1, ids[i]);
                CompactWriteHelpers.BindCompactJsonString(stmt, extraParamIdx, extraJsons[i], allowCompactExtra, dictId);
                if (SqliteRaw.StepDone(db, stmt) is { } stepErr) { return MapBulkWriteError(stepErr); }
                raw.sqlite3_reset(stmt);
            }
        }
        finally { stmt.Dispose(); }
        return null;
    }

    private async ValueTask<BulkApplied> RunBulkPerRowUpdateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DbLeaseSlot? slot,
        string databaseKey,
        CompiledSchemaCatalog catalog,
        CompiledCollection compiled,
        CompiledWhere clause,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        EnsureDictionariesLoadedRaw(SqliteRaw.GetHandle(conn), databaseKey);
        List<(string Name, object? Value)> selectParams = [.. clause.Parameters, ("@bulkLimit", MaxBulkDocuments + 1)];
        var selected = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            $"SELECT {compiled.SelectColumnsT0} FROM {compiled.QuotedTable} t0 WHERE ({clause.Sql}) ORDER BY t0.id ASC LIMIT @bulkLimit;",
            selectParams,
            reader => DocumentCodec.ReadRow(compiled.Schema, reader),
            cancellationToken).ConfigureAwait(false);

        var rows = selected switch
        {
            IReadOnlyList<StoredDocument> found => found,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (rows is null)
        {
            return selected switch
            {
                SqliteBusy b => new BulkApplied(StorageFailure.Busy(b.Detail), []),
                SqliteStorageFailure f => new BulkApplied(new StorageFailure(f.Detail), []),
                IReadOnlyList<StoredDocument> => new BulkApplied(new StorageFailure("Bulk update selection failed."), []),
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
            var id = rows[i].Id;
            var outcome = await ExecuteUpdateWithExistingAsync(conn, tx, slot, catalog, compiled, id, patch, partial: true, rows[i], cancellationToken, databaseKey).ConfigureAwait(false);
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
