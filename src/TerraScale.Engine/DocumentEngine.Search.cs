using System.Buffers;
using System.Text;
using System.Text.Unicode;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxSelectFields = 256;

    private static readonly string SearchTokensExceededMessage = $"Search query may contain at most {QueryLimits.MaxSearchTokens} terms.";

    private readonly record struct FtsQuery(string Expression, int Tokens);

    private ValueTask<QueryDocumentsOutcome> SearchCoreAsync(
        string databaseKey, string collectionName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure("Search query cannot be empty.")); }
        if (ValidateSearchRequest(collectionName, request) is { } invalid) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure(invalid)); }
        if (request.IsScored)
        {
            var scored = BuildSafeFtsQuery(request.Query);
            return scored.Tokens > QueryLimits.MaxSearchTokens
                ? ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure(SearchTokensExceededMessage))
                : ScoredSearchAsync(databaseKey, collectionName, request, scored.Expression, cancellationToken);
        }

        var singleStatement = request.Include is not { Count: > 0 } && !request.IncludeTotal;
        if (request.Include is not { Count: > 0 } && !cancellationToken.IsCancellationRequested
            && request.Where is null && request.Select is not { Count: > 0 })
        {
            Span<byte> ftsStack = stackalloc byte[1024];
            if (TryBuildSafeFtsQueryUtf8(request.Query, ftsStack, out var ftsLen, out var ftsTokens))
            {
                if (ftsTokens > QueryLimits.MaxSearchTokens) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure(SearchTokensExceededMessage)); }
                if (TryRentFastRawHandle(databaseKey, out var rawHotFast))
                {
                    using (rawHotFast)
                    {
                        if (rawHotFast.Slot.Catalog is { } fastCatalog)
                        {
                            if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { return ValueTask.FromResult<QueryDocumentsOutcome>(new CollectionNotFound(collectionName)); }
                            if (ftsLen == 0) { return ValueTask.FromResult<QueryDocumentsOutcome>(new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset)); }
                            if (BeginFastDeadline(rawHotFast.Handle, rawHotFast.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                            {
                                var ended = false;
                                try
                                {
                                    var result = ExecuteSearchNoWhereFastSync(rawHotFast.Handle, rawHotFast.State, fastCompiled, ftsStack.Slice(0, ftsLen), request.Limit, request.Offset, request.IncludeTotal, manageTx: request.IncludeTotal);
                                    ended = true;
                                    if (EndFastDeadline(rawHotFast.State)) { return ValueTask.FromResult<QueryDocumentsOutcome>(StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout)); }
                                    if (result is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueryDocumentsOutcome>(cancellationToken); }
                                    return ValueTask.FromResult(result);
                                }
                                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueryDocumentsOutcome>(cancellationToken); }
                                finally { if (!ended) { _ = EndFastDeadline(rawHotFast.State); } }
                            }
                        }
                    }
                }
            }
        }

        var ftsQuery = BuildSafeFtsQuery(request.Query);
        if (ftsQuery.Tokens > QueryLimits.MaxSearchTokens) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure(SearchTokensExceededMessage)); }

        if (request.Include is not { Count: > 0 } && !cancellationToken.IsCancellationRequested)
        {
            if (TryRentFastRawHandle(databaseKey, out var rawHot))
            {
                using (rawHot)
                {
                    if (rawHot.Slot.Catalog is { } fastCatalog && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                    {
                        var ended = false;
                        try
                        {
                            var result = ExecuteSearchHotSync(rawHot.Handle, rawHot.State, fastCatalog, collectionName, request, ftsQuery.Expression);
                            ended = true;
                            if (EndFastDeadline(rawHot.State)) { return ValueTask.FromResult<QueryDocumentsOutcome>(StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout)); }
                            if (result is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueryDocumentsOutcome>(cancellationToken); }
                            return ValueTask.FromResult(result);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueryDocumentsOutcome>(cancellationToken); }
                        finally { if (!ended) { _ = EndFastDeadline(rawHot.State); } }
                    }
                }
            }
            if (singleStatement && TryRentHotConnection(databaseKey, out var hot)) { return SearchWithHotAsync(hot, databaseKey, collectionName, request, ftsQuery.Expression, cancellationToken); }
        }

        return SearchSlowAsync(databaseKey, collectionName, request, ftsQuery.Expression, singleStatement, vectorHits: null, cancellationToken);
    }

    private ValueTask<DirectJsonReadOutcome> WriteSearchJsonCoreAsync(
        string databaseKey, string collectionName, SearchRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken = default)
    {
        if (request is null) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure("Search query cannot be empty.")); }
        if (ValidateSearchRequest(collectionName, request) is { } invalid) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(invalid)); }
        if (request.IsScored) { return WriteSearchJsonFallbackAsync(databaseKey, collectionName, request, destination, cancellationToken); }

        Span<byte> ftsStack = stackalloc byte[1024];
        if (TryBuildSafeFtsQueryUtf8(request.Query, ftsStack, out var ftsLen, out var ftsTokens))
        {
            if (ftsTokens > QueryLimits.MaxSearchTokens) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(SearchTokensExceededMessage)); }
            if (request.Select is not { Count: > 0 }
                && request.Include is not { Count: > 0 }
                && !cancellationToken.IsCancellationRequested
                && TryRentFastRawHandle(databaseKey, out var rawHot))
            {
                using (rawHot)
                {
                    if (rawHot.Slot.Catalog is { } fastCatalog)
                    {
                        if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new CollectionNotFound(collectionName)); }
                        if (ftsLen == 0)
                        {
                            if (request.Where is not null && QueryCompiler.CompileWhere(fastCompiled.Schema, request.Where, fastCatalog.Schemas, "t0") is QueryCompileError whereErr)
                            {
                                return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(whereErr.Message));
                            }
                            return ValueTask.FromResult(WriteQueryResponseDirectOutcome(destination, new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset)));
                        }
                        if (fastCompiled.Schema.Mode != CollectionMode.Schemaless
                            && fastCompiled.Schema.Fields.Count > 0
                            && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                        {
                            var ended = false;
                            try
                            {
                                var ftsSlice = ftsStack.Slice(0, ftsLen);
                                var direct = request.Where is null
                                    ? WriteSearchNoWhereFastJsonSync(rawHot.Handle, rawHot.State, fastCompiled, ftsSlice, request.Limit, request.Offset, request.IncludeTotal, destination)
                                    : WriteSearchWithWhereFastJsonSync(rawHot.Handle, rawHot.State, fastCatalog, fastCompiled, Encoding.UTF8.GetString(ftsSlice), request, destination);
                                ended = true;
                                if (EndFastDeadline(rawHot.State)) { return ValueTask.FromResult<DirectJsonReadOutcome>(StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout)); }
                                if (direct is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<DirectJsonReadOutcome>(cancellationToken); }
                                return ValueTask.FromResult(direct);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<DirectJsonReadOutcome>(cancellationToken); }
                            finally { if (!ended) { _ = EndFastDeadline(rawHot.State); } }
                        }
                    }
                }
            }
        }

        return WriteSearchJsonFallbackAsync(databaseKey, collectionName, request, destination, cancellationToken);
    }

    private async ValueTask<DirectJsonReadOutcome> WriteSearchJsonFallbackAsync(
        string databaseKey, string collectionName, SearchRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        var outcome = await SearchAsync(databaseKey, collectionName, request, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            QueryResponse resp => WriteQueryResponseDirectOutcome(destination, resp),
            CollectionNotFound nf => nf,
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static DirectJsonReadOutcome WriteSearchNoWhereFastJsonSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, ReadOnlySpan<byte> ftsQueryUtf8, int limit, int offset, bool includeTotal, IBufferWriter<byte> destination)
    {
        if (includeTotal) { return WriteSearchNoWhereFastWithTotalJsonSync(db, state, compiled, ftsQueryUtf8, limit, offset, destination); }
        var sql = offset == 0 ? compiled.SearchNoWhereZeroOffsetPositionalSql : compiled.SearchNoWherePositionalSql;
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); }
            var resetDone = false;
            try { return WriteSearchNoWhereFastJsonCore(db, compiled, ftsQueryUtf8, limit, offset, stmt, pStmt, useFastStep, destination, out resetDone); }
            finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
        }
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
        var healthy = false; var wasReset = false;
        try
        {
            var stmt = lease.Stmt!; var pStmt = lease.StmtPtr; var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                var outcome = WriteSearchNoWhereFastJsonCore(db, compiled, ftsQueryUtf8, limit, offset, stmt, pStmt, useFastStep, destination, out wasReset);
                healthy = outcome is DirectJsonWritten; return outcome;
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static DirectJsonReadOutcome WriteSearchNoWhereFastWithTotalJsonSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, ReadOnlySpan<byte> ftsQueryUtf8, int limit, int offset, IBufferWriter<byte> destination)
    {
        if (!TryBeginDeferredRaw(db, state, out var txFail)) { return txFail; }
        try
        {
            var sql = offset == 0 ? compiled.SearchNoWhereZeroOffsetPositionalSql : compiled.SearchNoWherePositionalSql;
            var useFastStep = state is { HasProgressHandler: false };
            int itemCount;
            if (state is { IsExclusiveHot: true })
            {
                if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); }
                var resetDone = false;
                try { if (WriteSearchItemsDirectUtf8Core(db, compiled, ftsQueryUtf8, limit, offset, stmt, pStmt, useFastStep, destination, out itemCount, out resetDone) is { } err) { return err; } }
                finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
            }
            else
            {
                if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
                var healthy = false; var wasReset = false;
                try
                {
                    var stmt = lease.Stmt!; var pStmt = lease.StmtPtr; var added = false;
                    try
                    {
                        if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                        if (WriteSearchItemsDirectUtf8Core(db, compiled, ftsQueryUtf8, limit, offset, stmt, pStmt, useFastStep, destination, out itemCount, out wasReset) is { } err) { return err; }
                        healthy = true;
                    }
                    finally { if (added) { stmt.DangerousRelease(); } }
                }
                finally { lease.Return(healthy, alreadyReset: wasReset); }
            }

            long total;
            if (itemCount < limit && (offset == 0 || itemCount > 0)) { total = (long)offset + itemCount; }
            else if (!TryExecuteScalarInt64Utf8ParamRaw(db, state, compiled.SearchCountNoWherePositionalSql, ftsQueryUtf8, isStaticSafe: true, out total, out var countErr)) { return countErr; }
            return FinishDirectSearchPageJson(destination, itemCount, total, limit, offset);
        }
        finally { SqliteRaw.RollbackQuietlyRaw(db, state); }
    }

    private static DirectJsonReadOutcome WriteSearchWithWhereFastJsonSync(
        sqlite3 db, RawHandleState? state, CompiledSchemaCatalog catalog, CompiledCollection compiled, string ftsQuery, SearchRequest request, IBufferWriter<byte> destination)
    {
        var whereOutcome = QueryCompiler.CompileWhere(compiled.Schema, request.Where, catalog.Schemas, "t0");
        if (whereOutcome is QueryCompileError error) { return new EngineValidationFailure(error.Message); }
        var where = whereOutcome switch { CompiledWhere w => w, QueryCompileError => default };
        var plan = new SearchPlan(compiled.Schema, compiled, ftsQuery, where);
        var sql = $"SELECT {compiled.SelectColumnsT0} FROM {plan.Source} WHERE {plan.Predicate} ORDER BY f.rank ASC, t0.rowid ASC LIMIT @_limit OFFSET @_offset;";
        var parameters = plan.Parameters(2);
        parameters.Add(("@_limit", request.Limit));
        parameters.Add(("@_offset", request.Offset));
        var useFastStep = state is { HasProgressHandler: false };
        if (request.IncludeTotal && !TryBeginDeferredRaw(db, state, out var txFail)) { return txFail; }
        try
        {
            if (SqliteRaw.RentStatement(db, state, sql, out var lease) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
            var healthy = false; var wasReset = false; var itemCount = 0;
            try
            {
                var stmt = lease.Stmt!; var pStmt = lease.StmtPtr; var added = false;
                try
                {
                    if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                    SqliteRaw.BindNamedParameters(stmt, pStmt, parameters);
                    if (!request.IncludeTotal)
                    {
                        var rc = DocumentCodec.WriteRowsBatchDirectUtf8(compiled, stmt, pStmt, request.Limit, request.Offset, null, destination, out itemCount, useFastStep: useFastStep);
                        if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
                        wasReset = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
                        healthy = true;
                        return new DirectJsonWritten(itemCount);
                    }
                    if (WriteSearchItemsDirectLoopUtf8(db, compiled, stmt, pStmt, useFastStep, destination, out itemCount, out wasReset) is { } err) { return err; }
                    healthy = true;
                }
                finally { if (added) { stmt.DangerousRelease(); } }
            }
            finally { lease.Return(healthy, alreadyReset: wasReset); }

            long total;
            if (itemCount < request.Limit && (request.Offset == 0 || itemCount > 0)) { total = (long)request.Offset + itemCount; }
            else if (!TryExecuteScalarInt64NamedRaw(db, state, $"SELECT COUNT(*) FROM {plan.Source} WHERE {plan.Predicate};", plan.Parameters(0), out total, out var countErr)) { return countErr; }
            return FinishDirectSearchPageJson(destination, itemCount, total, request.Limit, request.Offset);
        }
        finally { if (request.IncludeTotal) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
    }

    private static DirectJsonWritten FinishDirectSearchPageJson(IBufferWriter<byte> destination, int itemCount, long total, int limit, int offset)
    {
        var dst = destination.GetSpan(96); var pos = 0;
        QueryResponseJsonConverter.WritePageMetadata(destination, ref dst, ref pos, total, limit, offset);
        StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, 1);
        dst[pos++] = (byte)'}';
        destination.Advance(pos);
        return new DirectJsonWritten(itemCount);
    }

    private static StorageFailure? WriteSearchItemsDirectUtf8Core(
        sqlite3 db, CompiledCollection compiled, ReadOnlySpan<byte> ftsQueryUtf8, int limit, int offset,
        sqlite3_stmt stmt, nint pStmt, bool useFastStep, IBufferWriter<byte> destination, out int itemCount, out bool resetDone)
    {
        if (pStmt != 0)
        {
            _ = NativeSqlite.BindUtf8Static(pStmt, 1, ftsQueryUtf8);
            _ = NativeSqlite.BindInt64(pStmt, 2, limit);
            if (offset != 0) { _ = NativeSqlite.BindInt64(pStmt, 3, offset); }
        }
        else
        {
            raw.sqlite3_bind_text(stmt, 1, ftsQueryUtf8);
            raw.sqlite3_bind_int64(stmt, 2, limit);
            if (offset != 0) { raw.sqlite3_bind_int64(stmt, 3, offset); }
        }
        return WriteSearchItemsDirectLoopUtf8(db, compiled, stmt, pStmt, useFastStep, destination, out itemCount, out resetDone);
    }

    private static StorageFailure? WriteSearchItemsDirectLoopUtf8(
        sqlite3 db, CompiledCollection compiled, sqlite3_stmt stmt, nint pStmt, bool useFastStep,
        IBufferWriter<byte> destination, out int itemCount, out bool resetDone)
    {
        itemCount = 0; resetDone = false;
        var head = destination.GetSpan(16);
        "{\"items\":["u8.CopyTo(head);
        destination.Advance(10);
        int rc;
        while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
        {
            if (itemCount > 0) { var comma = destination.GetSpan(1); comma[0] = (byte)','; destination.Advance(1); }
            if (!DocumentCodec.TryWriteRowDirectUtf8(compiled, stmt, pStmt, destination))
            {
                StoredDocumentJsonConverter.WriteDocumentUtf8(destination, DocumentCodec.ReadRowRaw(compiled, stmt, pStmt));
            }
            itemCount++;
        }
        if (rc == raw.SQLITE_DONE) { resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK; return null; }
        return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private static DirectJsonReadOutcome WriteSearchNoWhereFastJsonCore(
        sqlite3 db, CompiledCollection compiled, ReadOnlySpan<byte> ftsQueryUtf8, int limit, int offset,
        sqlite3_stmt stmt, nint pStmt, bool useFastStep, IBufferWriter<byte> destination, out bool resetDone)
    {
        resetDone = false;
        int rc;
        int itemCount;
        if (pStmt != 0)
        {
            NativeSqlite.BindUtf8Static(pStmt, 1, ftsQueryUtf8);
            NativeSqlite.BindInt64(pStmt, 2, limit);
            if (offset != 0) { NativeSqlite.BindInt64(pStmt, 3, offset); }
            rc = DocumentCodec.WriteRowsBatchDirectUtf8(compiled, stmt, pStmt, limit, offset, null, destination, out itemCount, useFastStep: useFastStep);
            if (rc == raw.SQLITE_DONE) { resetDone = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; return new DirectJsonWritten(itemCount); }
        }
        else
        {
            raw.sqlite3_bind_text(stmt, 1, ftsQueryUtf8);
            raw.sqlite3_bind_int64(stmt, 2, limit);
            if (offset != 0) { raw.sqlite3_bind_int64(stmt, 3, offset); }
            rc = DocumentCodec.WriteRowsBatchDirectUtf8(compiled, stmt, 0, limit, offset, null, destination, out itemCount);
            if (rc == raw.SQLITE_DONE) { resetDone = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; return new DirectJsonWritten(itemCount); }
        }
        return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private async ValueTask<QueryDocumentsOutcome> SearchWithHotAsync(
        HotConnLease hot, string databaseKey, string collectionName, SearchRequest request, string ftsQuery, CancellationToken cancellationToken)
    {
        using (hot)
        {
            return await WithinDeadlineAsync<QueryDocumentsOutcome>(
                hot.Connection, SqliteAdapter.ReadCommandTimeout,
                token => LoadAndSearchAsync(databaseKey, new ReadScope(hot.Connection, null, token), collectionName, request, ftsQuery, vectorHits: null, token),
                static budget => StorageFailure.TimedOut(budget), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<QueryDocumentsOutcome> SearchSlowAsync(
        string databaseKey, string collectionName, SearchRequest request, string ftsQuery, bool singleStatement, IReadOnlyList<VectorSearchHit>? vectorHits, CancellationToken cancellationToken)
    {
        if (!IsPlatformDatabaseKey(databaseKey) && !_hot.IsHot(databaseKey)
            && await TryReadColdAsync(databaseKey, new ColdReadRequest(collectionName, new ColdTextSearch(request, ftsQuery), SmallSnapshotOnly: true), cancellationToken).ConfigureAwait(false)
                is { } cold && cold is QueryDocumentsOutcome result)
        {
            return result;
        }

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope when singleStatement => await RunSingleReadAsync<QueryDocumentsOutcome>(
                connScope, scope => LoadAndSearchAsync(databaseKey, scope, collectionName, request, ftsQuery, vectorHits, scope.Token), static failure => failure, useDeadline: true, cancellationToken).ConfigureAwait(false),
            HotConnectionScope connScope => await RunReadAsync<QueryDocumentsOutcome>(
                connScope, scope => LoadAndSearchAsync(databaseKey, scope, collectionName, request, ftsQuery, vectorHits, scope.Token), static failure => failure, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal && request.Vector is null ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static QueryDocumentsOutcome ExecuteSearchHotSync(
        sqlite3 db, RawHandleState state, CompiledSchemaCatalog catalog, string collectionName, SearchRequest request, string ftsQuery)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
        if (ftsQuery.Length == 0)
        {
            if (request.Where is not null && QueryCompiler.CompileWhere(compiled.Schema, request.Where, catalog.Schemas, "t0") is QueryCompileError whereErr)
            {
                return new EngineValidationFailure(whereErr.Message);
            }
            return new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset);
        }
        if (request.Where is null && request.Select is not { Count: > 0 } && request.Include is not { Count: > 0 })
        {
            return ExecuteSearchNoWhereFastSync(db, state, compiled, ftsQuery, request.Limit, request.Offset, request.IncludeTotal, manageTx: request.IncludeTotal);
        }

        var schema = compiled.Schema;
        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, catalog.Schemas, "t0");
        if (whereOutcome is QueryCompileError error) { return new EngineValidationFailure(error.Message); }
        var where = whereOutcome switch { CompiledWhere w => w, QueryCompileError => default };
        var plan = new SearchPlan(schema, compiled, ftsQuery, request.Where is null ? null : where);
        if (request.IncludeTotal && !TryBeginDeferredRaw(db, state, out var txFail)) { return txFail; }
        try
        {
            var fetched = ExecuteSearchPlanRaw(db, state, plan, request, catalog.Schemas, out var projection);
            if (fetched is StorageFailure fetchFailure) { return fetchFailure; }
            var rows = fetched switch { List<StoredDocument> list => list, StorageFailure => [] };
            long total = -1;
            if (request.IncludeTotal)
            {
                if (rows.Count < request.Limit && (request.Offset == 0 || rows.Count > 0)) { total = (long)request.Offset + rows.Count; }
                else if (!TryExecuteScalarInt64NamedRaw(db, state, $"SELECT COUNT(*) FROM {plan.Source} WHERE {plan.Predicate};", plan.Parameters(0), out total, out var countErr)) { return countErr; }
            }
            var alreadyProjected = projection is not null && !projection.NeedsPostSelectFilter;
            var items = alreadyProjected ? rows : ProjectSelect(rows, request.Select, request.Include);
            return new QueryResponse(items, total, request.Limit, request.Offset);
        }
        finally { if (request.IncludeTotal) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
    }

    private static QueryDocumentsOutcome ExecuteSearchNoWhereFastSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, string ftsQuery, int limit, int offset, bool includeTotal = false, bool manageTx = false)
    {
        Span<byte> stackBuf = stackalloc byte[1024];
        if (ftsQuery.Length <= 340 && Utf8.FromUtf16(ftsQuery, stackBuf, out _, out var written) == OperationStatus.Done)
        {
            return ExecuteSearchNoWhereFastSync(db, state, compiled, stackBuf.Slice(0, written), limit, offset, includeTotal, manageTx, isStaticSafe: true);
        }
        return ExecuteSearchNoWhereFastSync(db, state, compiled, Encoding.UTF8.GetBytes(ftsQuery), limit, offset, includeTotal, manageTx, isStaticSafe: false);
    }

    private static QueryDocumentsOutcome ExecuteSearchNoWhereFastSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, ReadOnlySpan<byte> ftsQueryUtf8, int limit, int offset, bool includeTotal = false, bool manageTx = false, bool isStaticSafe = true)
    {
        if (manageTx && !TryBeginDeferredRaw(db, state, out var txFail)) { return txFail; }
        try
        {
            var sql = offset == 0 ? compiled.SearchNoWhereZeroOffsetPositionalSql : compiled.SearchNoWherePositionalSql;
            var useFastStep = state is { HasProgressHandler: false };
            QueryDocumentsOutcome outcome;
            if (state is { IsExclusiveHot: true })
            {
                if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); }
                var resetDone = false;
                try { outcome = ExecuteSearchNoWhereFastCore(db, compiled, ftsQueryUtf8, limit, offset, stmt, pStmt, isStaticSafe, useFastStep, out resetDone); }
                finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
            }
            else
            {
                if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
                var healthy = false; var wasReset = false;
                try
                {
                    var stmt = lease.Stmt!; var pStmt = lease.StmtPtr; var added = false;
                    try
                    {
                        if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                        outcome = ExecuteSearchNoWhereFastCore(db, compiled, ftsQueryUtf8, limit, offset, stmt, pStmt, isStaticSafe, useFastStep, out wasReset);
                        healthy = outcome is QueryResponse;
                    }
                    finally { if (added) { stmt.DangerousRelease(); } }
                }
                finally { lease.Return(healthy, alreadyReset: wasReset); }
            }
            if (!includeTotal || outcome is not QueryResponse resp) { return outcome; }
            long total;
            if (resp.Items.Count < limit && (offset == 0 || resp.Items.Count > 0)) { total = (long)offset + resp.Items.Count; }
            else if (!TryExecuteScalarInt64Utf8ParamRaw(db, state, compiled.SearchCountNoWherePositionalSql, ftsQueryUtf8, isStaticSafe, out total, out var countErr)) { return countErr; }
            return new QueryResponse(resp.Items, total, limit, offset);
        }
        finally { if (manageTx) { SqliteRaw.RollbackQuietlyRaw(db, state); } }
    }

    private static QueryDocumentsOutcome ExecuteSearchNoWhereFastCore(
        sqlite3 db, CompiledCollection compiled, ReadOnlySpan<byte> ftsQueryUtf8, int limit, int offset,
        sqlite3_stmt stmt, nint pStmt, bool isStaticSafe, bool useFastStep, out bool resetDone)
    {
        resetDone = false;
        int rc;
        List<StoredDocument> rows;
        if (pStmt != 0)
        {
            if (isStaticSafe) { NativeSqlite.BindUtf8Static(pStmt, 1, ftsQueryUtf8); } else { NativeSqlite.BindUtf8(pStmt, 1, ftsQueryUtf8); }
            NativeSqlite.BindInt64(pStmt, 2, limit);
            if (offset != 0) { NativeSqlite.BindInt64(pStmt, 3, offset); }
            rc = DocumentCodec.ReadRowsBatchRaw(compiled.Schema, compiled, null, stmt, pStmt, limit, -1, 0, 0, null, out rows, out _, out _, useFastStep: useFastStep);
            if (rc == raw.SQLITE_DONE) { resetDone = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; return new QueryResponse(rows, -1, limit, offset); }
        }
        else
        {
            raw.sqlite3_bind_text(stmt, 1, ftsQueryUtf8);
            raw.sqlite3_bind_int64(stmt, 2, limit);
            if (offset != 0) { raw.sqlite3_bind_int64(stmt, 3, offset); }
            rc = DocumentCodec.ReadRowsBatchRaw(compiled.Schema, compiled, null, stmt, limit, -1, 0, 0, null, out rows, out _, out _);
            if (rc == raw.SQLITE_DONE) { resetDone = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; return new QueryResponse(rows, -1, limit, offset); }
        }
        return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private static string? ValidateSearchRequest(string collectionName, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Query)) { return "Search query cannot be empty."; }
        if (request.Query.Length > QueryLimits.MaxSearchQueryLength) { return $"Search query may be at most {QueryLimits.MaxSearchQueryLength} characters."; }
        var maxLimit = request.IdsOnly ? SearchLimits.MaxIdsLimit : SearchLimits.MaxLimit;
        if (request.Limit < 1 || request.Limit > maxLimit) { return $"Search limit must be between 1 and {maxLimit}."; }
        if (request.Offset < 0) { return "Search offset must be non-negative."; }
        if (string.IsNullOrWhiteSpace(collectionName)) { return "Collection name is required."; }
        return ValidateSelect(request.Select) ?? ValidateIncludes(request.Include) ?? ValidateScoredSearch(request);
    }

    private async ValueTask<QueryDocumentsOutcome> LoadAndSearchAsync(
        string databaseKey, ReadScope scope, string collectionName, SearchRequest request, string ftsQuery, IReadOnlyList<VectorSearchHit>? vectorHits, CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await ExecuteSearchCatalogAsync(scope, collectionName, request, ftsQuery, catalog, vectorHits, cancellationToken).ConfigureAwait(false),
        };
    }

    private static ValueTask<QueryDocumentsOutcome> ExecuteSearchCatalogAsync(
        ReadScope scope, string collectionName, SearchRequest request, string ftsQuery, CompiledSchemaCatalog catalog, IReadOnlyList<VectorSearchHit>? vectorHits, CancellationToken cancellationToken) =>
        !catalog.TryGetCollection(collectionName, out var compiled)
            ? ValueTask.FromResult<QueryDocumentsOutcome>(new CollectionNotFound(collectionName))
            : ExecuteSearchCoreAsync(scope, collectionName, request, ftsQuery, catalog.Schemas, compiled, catalog, vectorHits, cancellationToken);

    private static ValueTask<QueryDocumentsOutcome> ExecuteSearchAsync(
        ReadScope scope, string collectionName, SearchRequest request, string ftsQuery, Dictionary<string, CollectionDefinition> schemas, CancellationToken cancellationToken) =>
        ExecuteSearchCoreAsync(scope, collectionName, request, ftsQuery, schemas, compiled: null, catalog: null, vectorHits: null, cancellationToken);

    private static async ValueTask<QueryDocumentsOutcome> ExecuteSearchCoreAsync(
        ReadScope scope, string collectionName, SearchRequest request, string ftsQuery,
        Dictionary<string, CollectionDefinition> schemas, CompiledCollection? compiled, CompiledSchemaCatalog? catalog, IReadOnlyList<VectorSearchHit>? vectorHits, CancellationToken cancellationToken)
    {
        CollectionDefinition schema;
        if (compiled is not null) { schema = compiled.Schema; }
        else if (!schemas.TryGetValue(collectionName, out schema!)) { return new CollectionNotFound(collectionName); }

        if (request.IsScored) { return await ExecuteScoredSearchAsync(scope, request, schemas, schema, compiled, catalog, vectorHits, cancellationToken).ConfigureAwait(false); }

        if (ftsQuery.Length == 0) { return new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset); }

        if (compiled is not null && request.Where is null
            && request.Select is not { Count: > 0 } && request.Include is not { Count: > 0 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var db = SqliteRaw.GetHandle(scope.Conn);
            return ExecuteSearchNoWhereFastSync(db, SqliteAdapter.GetPooledHandleState(db), compiled, ftsQuery, request.Limit, request.Offset, request.IncludeTotal, manageTx: false);
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        return whereOutcome switch
        {
            QueryCompileError error => new EngineValidationFailure(error.Message),
            CompiledWhere where => await FetchSearchRowsAsync(scope, new SearchPlan(schema, compiled, ftsQuery, request.Where is null ? null : where), request, schemas, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private readonly record struct SearchPlan(CollectionDefinition Schema, CompiledCollection? Compiled, string FtsQuery, CompiledWhere? Where)
    {
        public string Fts => Compiled?.QuotedFtsTable ?? Identifiers.Quote(Identifiers.FtsTable(Schema.Name));
        public string Source => $"{Fts} f INNER JOIN {Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(Schema.Name))} t0 ON t0.rowid = f.rowid";
        public string Predicate => Where is { } where ? $"{Fts} MATCH @_fts AND ({where.Sql})" : $"{Fts} MATCH @_fts";
        public List<(string Name, object? Value)> Parameters(int extra)
        {
            var parameters = new List<(string Name, object? Value)>((Where?.Parameters.Count ?? 0) + extra + 1) { ("@_fts", FtsQuery) };
            if (Where is { } where) { parameters.AddRange(where.Parameters); }
            return parameters;
        }
    }

    private readonly union FetchSearchOutcome(List<StoredDocument>, StorageFailure);

    private static async ValueTask<QueryDocumentsOutcome> FetchSearchRowsAsync(
        ReadScope scope, SearchPlan plan, SearchRequest request, Dictionary<string, CollectionDefinition> schemas, CompiledSchemaCatalog? catalog, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        var fetched = ExecuteSearchPlanRaw(db, SqliteAdapter.GetPooledHandleState(db), plan, request, schemas, out var projection);
        if (fetched is StorageFailure fetchFailure) { return fetchFailure; }
        var rows = fetched switch { List<StoredDocument> list => list, StorageFailure => [] };

        long total = -1;
        if (request.IncludeTotal)
        {
            if (rows.Count < request.Limit && (request.Offset == 0 || rows.Count > 0)) { total = (long)request.Offset + rows.Count; }
            else
            {
                var countOutcome = await SqliteAdapter.ScalarAsync(scope.Conn, scope.Tx, $"SELECT COUNT(*) FROM {plan.Source} WHERE {plan.Predicate};", plan.Parameters(0), cancellationToken).ConfigureAwait(false);
                switch (countOutcome)
                {
                    case SqliteScalarValue sv: total = ToInt64(sv.Value); break;
                    case SqliteBusy b: return StorageFailure.Busy(b.Detail);
                    case SqliteStorageFailure f: return new StorageFailure(f.Detail);
                    case SqliteUniqueViolation u: return new StorageFailure(u.Detail);
                    case SqliteForeignKeyViolation fk: return new StorageFailure(fk.Detail);
                    case SqliteConstraintViolation c: return new StorageFailure(c.Detail);
                }
            }
        }

        var alreadyProjected = projection is not null && !projection.NeedsPostSelectFilter;
        return await FinalizeSearchRowsAsync(scope, plan.Schema, rows, request, total, alreadyProjected, schemas, catalog, cancellationToken).ConfigureAwait(false);
    }

    private static FetchSearchOutcome ExecuteSearchPlanRaw(
        sqlite3 db, RawHandleState? state, SearchPlan plan, SearchRequest request,
        Dictionary<string, CollectionDefinition> schemas, out ProjectedSelectPlan? projection)
    {
        var schema = plan.Schema;
        projection = ResolveProjection(plan.Compiled, schema, request.Select, request.Include, schemas);
        var selectCols = projection is not null ? DocumentCodec.BuildProjectedSelectColumns(projection, "t0") : plan.Compiled?.SelectColumnsT0 ?? DocumentCodec.BuildSelectColumns(schema, "t0");
        var parameters = plan.Parameters(2);
        parameters.Add(("@_limit", request.Limit));
        parameters.Add(("@_offset", request.Offset));
        var sql = $"SELECT {selectCols} FROM {plan.Source} WHERE {plan.Predicate} ORDER BY f.rank ASC, t0.rowid ASC LIMIT @_limit OFFSET @_offset;";

        if (SqliteRaw.RentStatement(db, state, sql, out var lease) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, lease.StmtPtr, parameters);
            var rc = DocumentCodec.ReadRowsBatchRaw(schema, plan.Compiled, projection, stmt, lease.StmtPtr, request.Limit, -1, 0, 0, null, out var rows, out _, out _, useFastStep: state is { HasProgressHandler: false });
            if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
            healthy = true;
            return rows;
        }
        finally { lease.Return(healthy); }
    }

    private static async ValueTask<QueryDocumentsOutcome> FinalizeSearchRowsAsync(
        ReadScope scope, CollectionDefinition schema, List<StoredDocument> rows, SearchRequest request,
        long total, bool alreadyProjected, Dictionary<string, CollectionDefinition> schemas, CompiledSchemaCatalog? catalog, CancellationToken cancellationToken)
    {
        if (request.Include is { Count: > 0 } includes && rows.Count > 0)
        {
            var hydrated = await HydrateIncludesAsync(scope, schema, rows, includes, schemas, cancellationToken, catalog).ConfigureAwait(false);
            return hydrated switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(alreadyProjected ? expanded : ProjectSelect(expanded, request.Select, includes), total, request.Limit, request.Offset),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }
        var items = alreadyProjected ? rows : ProjectSelect(rows, request.Select, request.Include);
        return new QueryResponse(items, total, request.Limit, request.Offset);
    }

    private static bool TryReadSearchToken(string raw, ref int index, out ReadOnlySpan<char> token)
    {
        while (index < raw.Length && !char.IsLetterOrDigit(raw, index)) { index++; }
        var start = index;
        while (index < raw.Length && char.IsLetterOrDigit(raw, index))
        {
            index += char.IsHighSurrogate(raw[index]) ? 2 : 1;
        }
        token = raw.AsSpan(start, index - start);
        return !token.IsEmpty;
    }

    private static bool TryBuildSafeFtsQueryUtf8(string raw, Span<byte> dest, out int written, out int tokens)
    {
        written = 0;
        tokens = 0;
        var i = 0;
        var pos = 0;
        var tokenCount = 0;
        while (TryReadSearchToken(raw, ref i, out var token))
        {
            tokenCount++;
            if (tokenCount > QueryLimits.MaxSearchTokens) { tokens = tokenCount; return true; }
            if (tokenCount > 1)
            {
                if (dest.Length - pos < 6) { return false; }
                " AND \""u8.CopyTo(dest.Slice(pos));
                pos += 6;
            }
            else
            {
                if (dest.Length - pos < 1) { return false; }
                dest[pos++] = (byte)'"';
            }
            var status = Utf8.FromUtf16(token, dest.Slice(pos), out _, out var bytesWritten, replaceInvalidSequences: true);
            if (status != OperationStatus.Done) { return false; }
            pos += bytesWritten;
            if (dest.Length - pos < 2) { return false; }
            dest[pos++] = (byte)'"';
            dest[pos++] = (byte)'*';
        }
        written = pos;
        tokens = tokenCount;
        return true;
    }

    private static FtsQuery BuildSafeFtsQuery(string raw)
    {
        var i = 0;
        if (!TryReadSearchToken(raw, ref i, out var first)) { return new FtsQuery(string.Empty, 0); }
        if (!TryReadSearchToken(raw, ref i, out var token)) { return new FtsQuery(string.Concat("\"", first, "\"*"), 1); }
        var sb = new StringBuilder(raw.Length + 16).Append('"').Append(first).Append("\"*");
        var tokenCount = 1;
        do { sb.Append(" AND \"").Append(token).Append("\"*"); tokenCount++; }
        while (TryReadSearchToken(raw, ref i, out token));
        return new FtsQuery(sb.ToString(), tokenCount);
    }

    internal static ProjectedSelectPlan? ResolveProjection(
        CompiledCollection? compiled, CollectionDefinition schema, IReadOnlyList<string>? select,
        IReadOnlyList<IncludeSpec>? includes, Dictionary<string, CollectionDefinition>? schemas)
    {
        if (select is not { Count: > 0 }) { return null; }
        var wanted = new HashSet<string>(select, StringComparer.Ordinal);
        var needsPostFilter = false;
        if (includes is { Count: > 0 })
        {
            if (schemas is null) { return null; }
            for (var i = 0; i < includes.Count; i++)
            {
                if (QueryCompiler.ResolveRelation(schema, includes[i].Relation, schemas) is not ResolvedRelation rel) { return null; }
                var rootField = rel.LocalField;
                var dot = rootField.IndexOf('.', StringComparison.Ordinal);
                if (dot > 0) { rootField = rootField[..dot]; }
                if (rootField is not ("id" or "createdAt" or "updatedAt") && wanted.Add(rootField)) { needsPostFilter = true; }
            }
        }
        if (schema.Mode == CollectionMode.Schemaless)
        {
            wanted.Remove("id"); wanted.Remove("createdAt"); wanted.Remove("updatedAt");
            return new ProjectedSelectPlan(CollectionMode.Schemaless, [], IncludeExtra: false, ExtraWhitelist: wanted, NeedsPostSelectFilter: needsPostFilter);
        }
        var typedFields = new List<FieldDefinition>(Math.Min(schema.Fields.Count, wanted.Count));
        if (schema.Mode == CollectionMode.Schema)
        {
            for (var i = 0; i < schema.Fields.Count; i++) { if (wanted.Contains(schema.Fields[i].Name)) { typedFields.Add(schema.Fields[i]); } }
            return new ProjectedSelectPlan(CollectionMode.Schema, typedFields, IncludeExtra: false, ExtraWhitelist: null, NeedsPostSelectFilter: needsPostFilter);
        }
        HashSet<string>? extraKeys = null;
        if (compiled is not null)
        {
            foreach (var name in wanted)
            {
                if (name is "id" or "createdAt" or "updatedAt") { continue; }
                if (compiled.FieldMap.TryGetValue(name, out var field)) { typedFields.Add(field); }
                else { (extraKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(name); }
            }
        }
        else
        {
            var matched = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < schema.Fields.Count; i++) { var field = schema.Fields[i]; if (wanted.Contains(field.Name)) { typedFields.Add(field); matched.Add(field.Name); } }
            foreach (var name in wanted) { if (name is "id" or "createdAt" or "updatedAt" || matched.Contains(name)) { continue; } (extraKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(name); }
        }
        return new ProjectedSelectPlan(CollectionMode.Hybrid, typedFields, IncludeExtra: extraKeys is { Count: > 0 }, ExtraWhitelist: extraKeys, NeedsPostSelectFilter: needsPostFilter);
    }

    private static IReadOnlyList<StoredDocument> ProjectSelect(IReadOnlyList<StoredDocument> items, IReadOnlyList<string>? select, IReadOnlyList<IncludeSpec>? includes)
    {
        if (select is not { Count: > 0 }) { return items; }
        var allowed = new HashSet<string>(select.Count + (includes?.Count ?? 0), StringComparer.Ordinal);
        for (var i = 0; i < select.Count; i++) { allowed.Add(select[i]); }
        if (includes is not null) { for (var i = 0; i < includes.Count; i++) { allowed.Add(IncludePropertyName(includes[i])); } }
        var projected = new StoredDocument[items.Count];
        for (var i = 0; i < items.Count; i++) { projected[i] = DocumentCodec.ApplySelect(items[i], allowed); }
        return projected;
    }

    private static string? ValidateSelect(IReadOnlyList<string>? select) =>
        SelectEntries.HasComputed(select)
            ? "Computed select entries ({\"as\",\"expr\"}) are available in query only."
            : ValidatePlainSelect(select);

    private static string? ValidatePlainSelect(IReadOnlyList<string>? select)
    {
        if (select is null) { return null; }
        if (select.Count > MaxSelectFields) { return $"Select accepts at most {MaxSelectFields} fields."; }
        for (var i = 0; i < select.Count; i++) { if (string.IsNullOrWhiteSpace(select[i])) { return $"Select entry {i} must name a field."; } }
        return null;
    }

    private static long ToInt64(object? value) => value switch
    {
        null => 0L,
        long l => l,
        _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
    };
}
