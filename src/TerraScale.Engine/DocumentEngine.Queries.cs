using System.Buffers;
using System.Runtime.CompilerServices;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxQueryLimit = 1000;

    private ValueTask<GetDocumentOutcome> GetDocumentCoreAsync(
        string databaseKey, string collectionName, string id,
        IReadOnlyList<IncludeSpec>? include = null, IReadOnlyList<string>? select = null, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id)) { return ValueTask.FromResult<GetDocumentOutcome>(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage)); }
        if (string.IsNullOrWhiteSpace(collectionName)) { return ValueTask.FromResult<GetDocumentOutcome>(new EngineValidationFailure("Collection name is required.")); }
        if (ValidateSelect(select) is { } selectError) { return ValueTask.FromResult<GetDocumentOutcome>(new EngineValidationFailure(selectError)); }
        if (ValidateIncludes(include) is { } includeError) { return ValueTask.FromResult<GetDocumentOutcome>(new EngineValidationFailure(includeError)); }

        if (include is not { Count: > 0 } && !cancellationToken.IsCancellationRequested)
        {
            if (TryRentFastRawHandle(databaseKey, out var rawHot))
            {
                using (rawHot)
                {
                    if (rawHot.Slot.Catalog is { } fastCatalog)
                    {
                        if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { return ValueTask.FromResult<GetDocumentOutcome>(new CollectionNotFound(collectionName)); }
                        var projection = ResolveProjection(fastCompiled, fastCompiled.Schema, select, include, fastCatalog.Schemas);
                        var fast = FetchSingleSync(rawHot.Handle, rawHot.State, fastCompiled, id, projection);
                        return ValueTask.FromResult<GetDocumentOutcome>(fast switch { StoredDocument d => d, DocumentNotFound nf => nf, StorageFailure f => f });
                    }
                }
            }
            if (TryRentHotConnection(databaseKey, out var hot)) { return GetDocumentWithHotAsync(hot, databaseKey, collectionName, id, include, select, cancellationToken); }
        }

        return GetDocumentSlowAsync(databaseKey, collectionName, id, include, select, cancellationToken);
    }

    private ValueTask<DirectJsonReadOutcome> WriteDocumentJsonCoreAsync(
        string databaseKey, string collectionName, string id, IBufferWriter<byte> destination,
        IReadOnlyList<IncludeSpec>? include = null, IReadOnlyList<string>? select = null, CancellationToken cancellationToken = default)
    {
        Span<byte> idBuf = stackalloc byte[128];
        if (!TryEncodeValidIdAscii(id, idBuf, out var idLen)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(Identifiers.InvalidDocumentIdMessage)); }
        if (string.IsNullOrWhiteSpace(collectionName)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure("Collection name is required.")); }
        if (ValidateSelect(select) is { } selectError) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(selectError)); }
        if (ValidateIncludes(include) is { } includeError) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(includeError)); }

        if (include is not { Count: > 0 } && !cancellationToken.IsCancellationRequested
            && TryRentFastRawHandle(databaseKey, out var rawHot))
        {
            using (rawHot)
            {
                if (rawHot.Slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new CollectionNotFound(collectionName)); }
                    var projection = select is { Count: > 0 } ? DocumentCodec.CompileDocumentProjection(fastCompiled, select) : null;
                    return ValueTask.FromResult(WriteSingleDocumentJsonSync(rawHot.Handle, rawHot.State, fastCompiled, projection, id, idBuf[..idLen], destination));
                }
            }
        }

        return WriteDocumentJsonFallbackAsync(databaseKey, collectionName, id, destination, include, select, cancellationToken);
    }

    private async ValueTask<DirectJsonReadOutcome> WriteDocumentJsonFallbackAsync(
        string databaseKey, string collectionName, string id, IBufferWriter<byte> destination,
        IReadOnlyList<IncludeSpec>? include, IReadOnlyList<string>? select, CancellationToken cancellationToken)
    {
        var outcome = await GetDocumentCoreAsync(databaseKey, collectionName, id, include, select, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc => WriteStoredDocumentDirectOutcome(destination, doc),
            CollectionNotFound nf => nf,
            DocumentNotFound dnf => dnf,
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static DirectJsonReadOutcome WriteStoredDocumentDirectOutcome(IBufferWriter<byte> destination, StoredDocument doc)
    {
        StoredDocumentJsonConverter.WriteDocumentUtf8(destination, doc);
        return new DirectJsonWritten(1);
    }

    internal static DirectJsonReadOutcome WriteQueryResponseDirectOutcome(IBufferWriter<byte> destination, QueryResponse resp)
    {
        QueryResponseJsonConverter.WriteQueryResponseUtf8(destination, resp);
        return new DirectJsonWritten(resp.Items?.Count ?? 0);
    }

    private static DirectJsonReadOutcome WriteSingleDocumentJsonSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, CompiledDocumentProjection? projection,
        string id, ReadOnlySpan<byte> idUtf8, IBufferWriter<byte> destination)
    {
        var sql = projection?.Sql ?? compiled.SelectByIdPositionalSql;
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); }
            var resetDone = false;
            try { return WriteSingleDocumentJsonCore(db, compiled, projection, id, idUtf8, stmt, pStmt, useFastStep, destination, out resetDone); }
            finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
        }
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                var outcome = WriteSingleDocumentJsonCore(db, compiled, projection, id, idUtf8, stmt, pStmt, useFastStep, destination, out wasReset);
                healthy = outcome is not StorageFailure;
                return outcome;
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static DirectJsonReadOutcome WriteSingleDocumentJsonCore(
        sqlite3 db, CompiledCollection compiled, CompiledDocumentProjection? projection, string id, ReadOnlySpan<byte> idUtf8,
        sqlite3_stmt stmt, nint pStmt, bool useFastStep, IBufferWriter<byte> destination, out bool resetDone)
    {
        resetDone = false;
        int rc;
        if (pStmt != 0)
        {
            NativeSqlite.BindUtf8Static(pStmt, 1, idUtf8);
            rc = useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt);
        }
        else
        {
            raw.sqlite3_bind_text(stmt, 1, idUtf8);
            rc = raw.sqlite3_step(stmt);
        }

        if (rc is raw.SQLITE_ROW or raw.SQLITE_DONE)
        {
            if (rc == raw.SQLITE_ROW)
            {
                DocumentCodec.WriteDocumentById(compiled, projection, stmt, pStmt, idUtf8, destination);
            }
            resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
            return rc == raw.SQLITE_ROW ? new DirectJsonWritten(1) : new DocumentNotFound(compiled.Schema.Name, id);
        }

        return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private async ValueTask<GetDocumentOutcome> GetDocumentWithHotAsync(
        HotConnLease hot, string databaseKey, string collectionName, string id, IReadOnlyList<IncludeSpec>? include, IReadOnlyList<string>? select, CancellationToken cancellationToken)
    {
        using (hot) { return await LoadAndGetDocumentAsync(databaseKey, new ReadScope(hot.Connection, null, cancellationToken), collectionName, id, include, select, cancellationToken).ConfigureAwait(false); }
    }

    private async ValueTask<GetDocumentOutcome> GetDocumentSlowAsync(
        string databaseKey, string collectionName, string id, IReadOnlyList<IncludeSpec>? include, IReadOnlyList<string>? select, CancellationToken cancellationToken)
    {
        if (!IsPlatformDatabaseKey(databaseKey) && !_hot.IsHot(databaseKey)
            && await ReadColdDocumentAsync(databaseKey, collectionName, id, include, select, cancellationToken).ConfigureAwait(false) is { } cold)
        {
            return cold;
        }

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope when include is { Count: > 0 } => await RunReadAsync<GetDocumentOutcome>(
                connScope, scope => LoadAndGetDocumentAsync(databaseKey, scope, collectionName, id, include, select, scope.Token), static failure => failure, cancellationToken).ConfigureAwait(false),
            HotConnectionScope connScope => await RunSingleReadAsync<GetDocumentOutcome>(
                connScope, scope => LoadAndGetDocumentAsync(databaseKey, scope, collectionName, id, include, select, scope.Token), static failure => failure, useDeadline: false, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new DocumentNotFound(collectionName, id),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private ValueTask<QueryDocumentsOutcome> QueryCoreAsync(
        string databaseKey, string collectionName, QueryRequest request, CancellationToken cancellationToken = default)
    {
        if (ValidateQueryRequest(collectionName, request) is { } invalid) { return ValueTask.FromResult<QueryDocumentsOutcome>(new EngineValidationFailure(invalid)); }
        MaybeRequestCreatedAtIndex(databaseKey, collectionName, request);
        if (request.Select is SelectEntries { Computed.Count: > 0 } entries) { return QueryComputedAsync(databaseKey, collectionName, request, entries, cancellationToken); }

        var singleStatement = !request.IncludeTotal && request.Include is not { Count: > 0 };
        if (request.Include is not { Count: > 0 } && !cancellationToken.IsCancellationRequested)
        {
            if (TryRentFastRawHandle(databaseKey, out var rawHot))
            {
                using (rawHot)
                {
                    if (rawHot.Slot.Catalog is { } fastCatalog && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                    {
                        var ended = false;
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        try
                        {
                            var result = ExecuteQueryHotSync(rawHot.Handle, rawHot.State, fastCatalog, collectionName, request);
                            ended = true;
                            if (EndFastDeadline(rawHot.State)) { return ValueTask.FromResult<QueryDocumentsOutcome>(QueryTimedOut(SqliteAdapter.ReadCommandTimeout, collectionName, request, "fast_hot", started)); }
                            if (result is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueryDocumentsOutcome>(cancellationToken); }
                            return ValueTask.FromResult(result);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<QueryDocumentsOutcome>(cancellationToken); }
                        finally { if (!ended) { _ = EndFastDeadline(rawHot.State); } }
                    }
                }
            }
            if (singleStatement && TryRentHotConnection(databaseKey, out var hot)) { return QueryWithHotAsync(hot, databaseKey, collectionName, request, cancellationToken); }
        }

        return QuerySlowAsync(databaseKey, collectionName, request, singleStatement, cancellationToken);
    }

    private ValueTask<DirectJsonReadOutcome> WriteQueryJsonCoreAsync(
        string databaseKey, string collectionName, QueryRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken = default)
    {
        if (ValidateQueryRequest(collectionName, request) is { } invalid) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure(invalid)); }
        MaybeRequestCreatedAtIndex(databaseKey, collectionName, request);

        if (request.Include is not { Count: > 0 }
            && !SelectEntries.HasComputed(request.Select)
            && !cancellationToken.IsCancellationRequested
            && TryRentFastRawHandle(databaseKey, out var rawHot))
        {
            using (rawHot)
            {
                if (rawHot.Slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new CollectionNotFound(collectionName)); }
                    if (BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                    {
                        var ended = false;
                        var usedFastSimple = false;
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        try
                        {
                            DirectJsonReadOutcome direct;
                            if (request.Cursor is null
                                && (!request.IncludeTotal || request.Offset == 0)
                                && request.Select is not { Count: > 0 }
                                && fastCompiled.Schema.Mode != CollectionMode.Schemaless
                                && fastCompiled.Schema.Fields.Count > 0
                                && fastCompiled.TryMatchSimpleQuery(request, out var plan, out var filterCount, out var v0, out var v1, out var v2, out var v3))
                            {
                                usedFastSimple = true;
                                direct = WriteFastSimpleQueryJsonSync(rawHot.Handle, rawHot.State, fastCompiled, plan, request, filterCount, v0, v1, v2, v3, destination);
                            }
                            else
                            {
                                direct = ExecuteQueryHotSync(rawHot.Handle, rawHot.State, fastCatalog, collectionName, request) switch
                                {
                                    QueryResponse resp => WriteQueryResponseDirectOutcome(destination, resp),
                                    CollectionNotFound nf => nf,
                                    EngineValidationFailure v => v,
                                    StorageFailure f => f,
                                };
                            }
                            ended = true;
                            if (EndFastDeadline(rawHot.State)) { return ValueTask.FromResult<DirectJsonReadOutcome>(QueryTimedOut(SqliteAdapter.ReadCommandTimeout, collectionName, request, usedFastSimple ? "fast_simple" : "fast_json", started)); }
                            if (direct is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<DirectJsonReadOutcome>(cancellationToken); }
                            return ValueTask.FromResult(direct);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<DirectJsonReadOutcome>(cancellationToken); }
                        finally { if (!ended) { _ = EndFastDeadline(rawHot.State); } }
                    }
                }
            }
        }

        return WriteQueryJsonFallbackAsync(databaseKey, collectionName, request, destination, cancellationToken);
    }

    private async ValueTask<DirectJsonReadOutcome> WriteQueryJsonFallbackAsync(
        string databaseKey, string collectionName, QueryRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        var outcome = await QueryAsync(databaseKey, collectionName, request, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            QueryResponse resp => WriteQueryResponseDirectOutcome(destination, resp),
            CollectionNotFound nf => nf,
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static DirectJsonReadOutcome WriteFastSimpleQueryJsonSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, CompiledSimpleQueryPlan plan, QueryRequest request,
        int filterCount, SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3, IBufferWriter<byte> destination)
    {
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, plan.Sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); }
            var resetDone = false;
            try { return WriteFastSimpleQueryJsonCore(db, compiled, plan, request, filterCount, v0, v1, v2, v3, stmt, pStmt, useFastStep, destination, out resetDone); }
            finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, plan.Sql); } }
        }
        if (SqliteRaw.RentStatement(db, state, plan.Sql, out var lease, skipClearBindings: true) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                var outcome = WriteFastSimpleQueryJsonCore(db, compiled, plan, request, filterCount, v0, v1, v2, v3, stmt, pStmt, useFastStep, destination, out wasReset);
                healthy = outcome is DirectJsonWritten;
                return outcome;
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static DirectJsonReadOutcome WriteFastSimpleQueryJsonCore(
        sqlite3 db, CompiledCollection compiled, CompiledSimpleQueryPlan plan, QueryRequest request,
        int filterCount, SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3,
        sqlite3_stmt stmt, nint pStmt, bool useFastStep, IBufferWriter<byte> destination, out bool resetDone)
    {
        resetDone = false;
        int rc;
        int itemCount;
        if (pStmt != 0)
        {
            Span<byte> bindScratch = stackalloc byte[512];
            BindSimpleQueryNative(pStmt, plan, request, filterCount, v0, v1, v2, v3, bindScratch);
            rc = DocumentCodec.WriteRowsBatchDirectUtf8(compiled, stmt, pStmt, request.Limit, request.Offset, plan, destination, out itemCount, useFastStep: useFastStep);
            if (rc == raw.SQLITE_DONE) { resetDone = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; return new DirectJsonWritten(itemCount); }
        }
        else
        {
            BindSimpleQueryManaged(stmt, plan, request, filterCount, v0, v1, v2, v3);
            rc = DocumentCodec.WriteRowsBatchDirectUtf8(compiled, stmt, 0, request.Limit, request.Offset, plan, destination, out itemCount);
            if (rc == raw.SQLITE_DONE) { resetDone = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; return new DirectJsonWritten(itemCount); }
        }
        return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
    }

    private async ValueTask<QueryDocumentsOutcome> QueryWithHotAsync(
        HotConnLease hot, string databaseKey, string collectionName, QueryRequest request, CancellationToken cancellationToken)
    {
        using (hot)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            return await WithinDeadlineAsync<QueryDocumentsOutcome>(
                hot.Connection, SqliteAdapter.ReadCommandTimeout,
                token => LoadAndQueryAsync(databaseKey, new ReadScope(hot.Connection, null, token), collectionName, request, token),
                budget => QueryTimedOut(budget, collectionName, request, "hot_conn", started), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<QueryDocumentsOutcome> QuerySlowAsync(
        string databaseKey, string collectionName, QueryRequest request, bool singleStatement, CancellationToken cancellationToken)
    {
        if (!IsPlatformDatabaseKey(databaseKey) && !_hot.IsHot(databaseKey)
            && await ReadColdQueryAsync(databaseKey, collectionName, request, cancellationToken).ConfigureAwait(false) is { } cold)
        {
            return cold;
        }

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        return openOutcome switch
        {
            HotConnectionScope connScope when singleStatement => await RunSingleReadAsync<QueryDocumentsOutcome>(
                connScope, scope => LoadAndQueryAsync(databaseKey, scope, collectionName, request, scope.Token), failure => EnrichQueryTimeout(failure, collectionName, request, "slow_single", started), useDeadline: true, cancellationToken).ConfigureAwait(false),
            HotConnectionScope connScope => await RunReadAsync<QueryDocumentsOutcome>(
                connScope, scope => LoadAndQueryAsync(databaseKey, scope, collectionName, request, scope.Token), failure => EnrichQueryTimeout(failure, collectionName, request, "slow_tx", started), cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static string? ValidateQueryRequest(string collectionName, QueryRequest? request)
    {
        if (request is null) { return "Query request body is required."; }
        if (string.IsNullOrWhiteSpace(collectionName)) { return "Collection name is required."; }
        if (request.Limit is < 1 or > MaxQueryLimit) { return $"Limit must be between 1 and {MaxQueryLimit}."; }
        if (request.Offset < 0) { return "Offset must be non-negative."; }
        if (request.Cursor is not null && request.Offset > 0) { return "Cursor and offset cannot be combined."; }
        return ValidatePlainSelect(request.Select) ?? ValidateIncludes(request.Include);
    }

    private async ValueTask<GetDocumentOutcome> LoadAndGetDocumentAsync(
        string databaseKey, ReadScope scope, string collectionName, string id,
        IReadOnlyList<IncludeSpec>? include, IReadOnlyList<string>? select, CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await ExecuteGetDocumentCatalogAsync(scope, collectionName, id, include, select, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<GetDocumentOutcome> ExecuteGetDocumentCatalogAsync(
        ReadScope scope, string collectionName, string id, IReadOnlyList<IncludeSpec>? include,
        IReadOnlyList<string>? select, CompiledSchemaCatalog catalog, CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }

        var projection = ResolveProjection(compiled, compiled.Schema, select, include, catalog.Schemas);
        var fetched = await FetchSingleAsync(scope.Conn, scope.Tx, compiled, id, cancellationToken, projection).ConfigureAwait(false);
        var hydrated = fetched switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument doc => await HydrateSingleAsync(scope, compiled.Schema, doc, include, catalog.Schemas, catalog, cancellationToken).ConfigureAwait(false),
        };
        return select is { Count: > 0 } && projection is not { NeedsPostSelectFilter: false }
            ? ProjectSingle(hydrated, select, include)
            : hydrated;
    }

    private static GetDocumentOutcome ProjectSingle(GetDocumentOutcome outcome, IReadOnlyList<string>? select, IReadOnlyList<IncludeSpec>? include) => outcome switch
    {
        StoredDocument doc => ProjectSelect([doc], select, include)[0],
        CollectionNotFound nf => nf,
        DocumentNotFound dnf => dnf,
        EngineValidationFailure v => v,
        StorageFailure f => f,
    };

    private static async ValueTask<GetDocumentOutcome> ExecuteGetDocumentAsync(
        ReadScope scope, string collectionName, string id, IReadOnlyList<IncludeSpec>? include,
        Dictionary<string, CollectionDefinition> schemas, CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema)) { return new CollectionNotFound(collectionName); }
        var fetched = await FetchSingleAsync(scope.Conn, scope.Tx, schema, id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument doc => await HydrateSingleAsync(scope, schema, doc, include, schemas, catalog: null, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<GetDocumentOutcome> HydrateSingleAsync(
        ReadScope scope, CollectionDefinition schema, StoredDocument doc, IReadOnlyList<IncludeSpec>? include,
        Dictionary<string, CollectionDefinition> schemas, CompiledSchemaCatalog? catalog, CancellationToken cancellationToken)
    {
        if (include is null || include.Count == 0) { return doc; }
        var expanded = await HydrateIncludesAsync(scope, schema, [doc], include, schemas, cancellationToken, catalog).ConfigureAwait(false);
        return expanded switch { IReadOnlyList<StoredDocument> list => list[0], EngineValidationFailure v => v, StorageFailure f => f };
    }

    private async ValueTask<QueryDocumentsOutcome> LoadAndQueryAsync(
        string databaseKey, ReadScope scope, string collectionName, QueryRequest request, CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await ExecuteQueryCatalogAsync(scope, collectionName, request, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private readonly record struct QueryPlan(CollectionDefinition Schema, CompiledCollection? Compiled, CompiledWhere Where, IReadOnlyList<SortKey> Keys, CursorPredicate? Cursor);
    private readonly record struct PagedRows(List<StoredDocument> Docs, object?[]? LastKeys, long? Matched = null);
    private readonly union FetchPagedOutcome(PagedRows, StorageFailure);
    private readonly union CompileQueryPlanOutcome(QueryPlan, EngineValidationFailure);

    private static QueryDocumentsOutcome ExecuteQueryHotSync(
        sqlite3 db, RawHandleState state, CompiledSchemaCatalog catalog, string collectionName, QueryRequest request)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
        if (request.Cursor is null && request.Select is not { Count: > 0 } && request.Include is not { Count: > 0 }
            && TryExecuteFastSimpleQuery(db, state, compiled, request, out var fastResult))
        {
            return fastResult;
        }
        return ExecuteQueryCatalogSync(db, state, compiled, request, catalog.Schemas);
    }

    private static bool TryExecuteFastSimpleQuery(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, QueryRequest request, out QueryDocumentsOutcome outcome)
    {
        if (!compiled.TryMatchSimpleQuery(request, out var plan, out var filterCount, out var v0, out var v1, out var v2, out var v3))
        {
            outcome = default;
            return false;
        }
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, plan.Sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr) { outcome = new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); return true; }
            var resetDone = false;
            try { outcome = ExecuteFastSimpleQueryCore(db, compiled, plan, request, filterCount, v0, v1, v2, v3, stmt, pStmt, useFastStep, out resetDone); return true; }
            finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, plan.Sql); } }
        }
        if (SqliteRaw.RentStatement(db, state, plan.Sql, out var lease, skipClearBindings: true) is { } prepErr) { outcome = new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); return true; }
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                outcome = ExecuteFastSimpleQueryCore(db, compiled, plan, request, filterCount, v0, v1, v2, v3, stmt, pStmt, useFastStep, out wasReset);
                healthy = outcome is QueryResponse;
                return true;
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static QueryDocumentsOutcome ExecuteFastSimpleQueryCore(
        sqlite3 db, CompiledCollection compiled, CompiledSimpleQueryPlan plan, QueryRequest request,
        int filterCount, SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3,
        sqlite3_stmt stmt, nint pStmt, bool useFastStep, out bool resetDone)
    {
        resetDone = false;
        int rc;
        List<StoredDocument> docs;
        object?[]? lastKeys;
        long total;
        if (pStmt != 0)
        {
            Span<byte> bindScratch = stackalloc byte[512];
            BindSimpleQueryNative(pStmt, plan, request, filterCount, v0, v1, v2, v3, bindScratch);
            rc = DocumentCodec.ReadRowsBatchRaw(compiled.Schema, compiled, null, stmt, pStmt, request.Limit, request.Limit, plan.KeyOrdinal, plan.KeyCount, plan.TotalOrdinal, out docs, out lastKeys, out total, plan.KeyColumnOrdinals, useFastStep: useFastStep);
            if (rc == raw.SQLITE_DONE) { resetDone = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
        }
        else
        {
            BindSimpleQueryManaged(stmt, plan, request, filterCount, v0, v1, v2, v3);
            rc = DocumentCodec.ReadRowsBatchRaw(compiled.Schema, compiled, null, stmt, request.Limit, request.Limit, plan.KeyOrdinal, plan.KeyCount, plan.KeyColumnOrdinals, plan.TotalOrdinal, out docs, out lastKeys, out total);
            if (rc == raw.SQLITE_DONE) { resetDone = raw.sqlite3_reset(stmt) == raw.SQLITE_OK; }
        }
        if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
        var nextCursor = lastKeys is not null ? DocumentCodec.EncodeCursorFast(plan.CursorPrefixUtf8, lastKeys) : null;
        var resolvedTotal = plan.TotalOrdinal is null ? -1L : (docs.Count > 0 ? total : 0L);
        return new QueryResponse(docs, resolvedTotal, request.Limit, request.Offset, nextCursor);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindSimpleQueryNative(
        nint pStmt, CompiledSimpleQueryPlan plan, QueryRequest request, int filterCount,
        SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3, Span<byte> scratch)
    {
        if (filterCount > 0)
        {
            var offset = 0;
            v0.BindNative(pStmt, 1, scratch, ref offset);
            if (filterCount > 1) { v1.BindNative(pStmt, 2, scratch, ref offset); }
            if (filterCount > 2) { v2.BindNative(pStmt, 3, scratch, ref offset); }
            if (filterCount > 3) { v3.BindNative(pStmt, 4, scratch, ref offset); }
        }
        NativeSqlite.BindInt64(pStmt, plan.LimitParamIndex, request.Limit);
        if (plan.OffsetParamIndex > 0) { NativeSqlite.BindInt64(pStmt, plan.OffsetParamIndex, request.Offset); }
    }

    private static void BindSimpleQueryManaged(
        sqlite3_stmt stmt, CompiledSimpleQueryPlan plan, QueryRequest request, int filterCount,
        SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3)
    {
        if (filterCount > 0)
        {
            BindSimpleScalar(stmt, 1, v0);
            if (filterCount > 1) { BindSimpleScalar(stmt, 2, v1); }
            if (filterCount > 2) { BindSimpleScalar(stmt, 3, v2); }
            if (filterCount > 3) { BindSimpleScalar(stmt, 4, v3); }
        }
        raw.sqlite3_bind_int64(stmt, plan.LimitParamIndex, request.Limit);
        if (plan.OffsetParamIndex > 0) { raw.sqlite3_bind_int64(stmt, plan.OffsetParamIndex, request.Offset); }
    }

    private static void BindSimpleScalar(sqlite3_stmt stmt, int index, SimpleScalarValue value)
    {
        if (value.Kind == SimpleScalarValue.TextKind) { raw.sqlite3_bind_text(stmt, index, value.TextValue!); }
        else if (value.Kind == SimpleScalarValue.Int64Kind) { raw.sqlite3_bind_int64(stmt, index, value.IntValue); }
        else { raw.sqlite3_bind_double(stmt, index, value.DoubleValue); }
    }

    private static QueryDocumentsOutcome ExecuteQueryCatalogSync(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, QueryRequest request, Dictionary<string, CollectionDefinition> schemas)
    {
        var compiledPlan = CompileQueryPlan(compiled.Schema, compiled, request, schemas, ProbeFor(db, state, compiled.Schema, compiled, request));
        if (compiledPlan is EngineValidationFailure invalid) { return invalid; }
        var plan = compiledPlan switch { QueryPlan p => p, EngineValidationFailure => default };
        var manageTx = request.IncludeTotal;
        if (manageTx && !TryBeginDeferredRaw(db, state, out var txFail)) { return txFail; }
        try
        {
            var fetched = ExecutePagedQueryPlan(db, state, plan, request, schemas, out var projection);
            if (fetched is StorageFailure fetchFailure) { return ExpressionFailureOr(fetchFailure); }
            var paged = fetched switch { PagedRows p => p, StorageFailure => new PagedRows([], null) };

            long total = -1;
            if (request.IncludeTotal)
            {
                var canDeriveTotal = request.Cursor is null && paged.Docs.Count < request.Limit && (request.Offset == 0 || paged.Docs.Count > 0);
                if (canDeriveTotal) { total = (long)request.Offset + paged.Docs.Count; }
                else if (paged.Matched is { } matched) { total = matched; }
                else
                {
                    var table = plan.Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(plan.Schema.Name));
                    var countSql = request.Where is null ? $"SELECT COUNT(*) FROM {table};" : $"SELECT COUNT(*) FROM {table} t0 WHERE {plan.Where.Sql};";
                    if (!TryExecuteScalarInt64NamedRaw(db, state, countSql, plan.Where.Parameters, out total, out var countErr)) { return countErr; }
                }
            }

            var nextCursor = paged.LastKeys is not null ? QueryCompiler.EncodeCursor(plan.Keys, paged.LastKeys) : null;
            var alreadyProjected = projection is not null && !projection.NeedsPostSelectFilter;
            var items = alreadyProjected ? paged.Docs : ProjectSelect(paged.Docs, request.Select, request.Include);
            return new QueryResponse(items, total, request.Limit, request.Offset, nextCursor);
        }
        finally
        {
            if (manageTx) { SqliteRaw.RollbackQuietlyRaw(db, state); }
        }
    }

    private static RelatedProbe ProbeFor(sqlite3 db, RawHandleState? state, CollectionDefinition schema, CompiledCollection? compiled, QueryRequest request) =>
        new(db, state, schema, request.IncludeTotal || (request.Sort is [var first, ..] && !(compiled is not null ? QueryCompiler.WalksIndex(compiled, first?.Field) : QueryCompiler.WalksIndex(schema, first?.Field))));

    private static CompileQueryPlanOutcome CompileQueryPlan(
        CollectionDefinition schema, CompiledCollection? compiled, QueryRequest request, Dictionary<string, CollectionDefinition> schemas, RelatedProbe? probe = null)
    {
        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0", probe: probe, compiled: compiled);
        var keysOutcome = QueryCompiler.BuildSortKeys(schema, request.Sort, "t0", schemas, compiled: compiled);
        if (whereOutcome is QueryCompileError whereError) { return new EngineValidationFailure(whereError.Message); }
        if (keysOutcome is QueryCompileError sortError) { return new EngineValidationFailure(sortError.Message); }
        var where = whereOutcome switch { CompiledWhere w => w, QueryCompileError => new CompiledWhere("1 = 0", []) };
        var keys = keysOutcome switch { IReadOnlyList<SortKey> list => list, QueryCompileError => [] };

        CursorPredicate? cursor = null;
        if (request.Cursor is { } rawCursor)
        {
            var decoded = QueryCompiler.DecodeCursor(rawCursor, keys);
            if (decoded is QueryCompileError cursorError) { return new EngineValidationFailure(cursorError.Message); }
            cursor = decoded switch { CursorPredicate predicate => predicate, QueryCompileError => null };
        }
        return new QueryPlan(schema, compiled, where, keys, cursor);
    }

    private static ValueTask<QueryDocumentsOutcome> ExecuteQueryAsync(
        ReadScope scope, string collectionName, QueryRequest request, Dictionary<string, CollectionDefinition> schemas, CancellationToken cancellationToken) =>
        ExecuteQueryCoreAsync(scope, collectionName, request, schemas, compiled: null, catalog: null, cancellationToken);

    private static ValueTask<QueryDocumentsOutcome> ExecuteQueryCatalogAsync(
        ReadScope scope, string collectionName, QueryRequest request, CompiledSchemaCatalog catalog, CancellationToken cancellationToken) =>
        !catalog.TryGetCollection(collectionName, out var compiled)
            ? ValueTask.FromResult<QueryDocumentsOutcome>(new CollectionNotFound(collectionName))
            : ExecuteQueryCoreAsync(scope, collectionName, request, catalog.Schemas, compiled, catalog, cancellationToken);

    private static async ValueTask<QueryDocumentsOutcome> ExecuteQueryCoreAsync(
        ReadScope scope, string collectionName, QueryRequest request, Dictionary<string, CollectionDefinition> schemas,
        CompiledCollection? compiled, CompiledSchemaCatalog? catalog, CancellationToken cancellationToken)
    {
        CollectionDefinition schema;
        if (compiled is not null)
        {
            schema = compiled.Schema;
            if (!request.IncludeTotal && request.Cursor is null && request.Select is not { Count: > 0 } && request.Include is not { Count: > 0 })
            {
                cancellationToken.ThrowIfCancellationRequested();
                var db = SqliteRaw.GetHandle(scope.Conn);
                if (TryExecuteFastSimpleQuery(db, SqliteAdapter.GetPooledHandleState(db), compiled, request, out var fastResult)) { return fastResult; }
            }
        }
        else if (!schemas.TryGetValue(collectionName, out schema!)) { return new CollectionNotFound(collectionName); }

        var handle = SqliteRaw.GetHandle(scope.Conn);
        var compiledPlan = CompileQueryPlan(schema, compiled, request, schemas, ProbeFor(handle, SqliteAdapter.GetPooledHandleState(handle), schema, compiled, request));
        if (compiledPlan is EngineValidationFailure invalid) { return invalid; }
        var plan = compiledPlan switch { QueryPlan p => p, EngineValidationFailure => default };
        return await FetchQueryRowsAsync(scope, plan, request, schemas, catalog, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<QueryDocumentsOutcome> FetchQueryRowsAsync(
        ReadScope scope, QueryPlan plan, QueryRequest request, Dictionary<string, CollectionDefinition> schemas,
        CompiledSchemaCatalog? catalog, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        var fetched = ExecutePagedQueryPlan(db, SqliteAdapter.GetPooledHandleState(db), plan, request, schemas, out var projection);
        if (fetched is StorageFailure fetchFailure) { return ExpressionFailureOr(fetchFailure); }
        var paged = fetched switch { PagedRows p => p, StorageFailure => new PagedRows([], null) };

        long total = -1;
        if (request.IncludeTotal)
        {
            var canDeriveTotal = request.Cursor is null && paged.Docs.Count < request.Limit && (request.Offset == 0 || paged.Docs.Count > 0);
            if (canDeriveTotal) { total = (long)request.Offset + paged.Docs.Count; }
            else if (paged.Matched is { } matched) { total = matched; }
            else
            {
                var table = plan.Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(plan.Schema.Name));
                var countSql = request.Where is null ? $"SELECT COUNT(*) FROM {table};" : $"SELECT COUNT(*) FROM {table} t0 WHERE {plan.Where.Sql};";
                var countOutcome = await SqliteAdapter.ScalarAsync(scope.Conn, scope.Tx, countSql, plan.Where.Parameters, cancellationToken).ConfigureAwait(false);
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
        return await FinalizeQueryRowsAsync(scope, plan, paged, request, total, alreadyProjected, schemas, catalog, cancellationToken).ConfigureAwait(false);
    }

    private static FetchPagedOutcome ExecutePagedQueryPlan(
        sqlite3 db, RawHandleState? state, QueryPlan plan, QueryRequest request,
        Dictionary<string, CollectionDefinition> schemas, out ProjectedSelectPlan? projection)
    {
        var schema = plan.Schema;
        var table = plan.Compiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var queryParams = new List<(string Name, object? Value)>(plan.Where.Parameters.Count + plan.Keys.Count + 2);
        queryParams.AddRange(plan.Where.Parameters);
        var predicate = plan.Where.Sql;
        if (plan.Cursor is { } cursor) { queryParams.AddRange(cursor.Parameters); predicate = $"({predicate}) AND {cursor.Sql}"; }
        for (var k = 0; k < plan.Keys.Count; k++) { if (plan.Keys[k].Parameters is { } keyParams) { queryParams.AddRange(keyParams); } }
        queryParams.Add(("@_limit", request.Limit));
        queryParams.Add(("@_offset", request.Offset));

        projection = ResolveProjection(plan.Compiled, schema, request.Select, request.Include, schemas);
        var selectCols = projection is not null
            ? DocumentCodec.BuildProjectedSelectColumns(projection, "t0")
            : plan.Compiled?.SelectColumnsT0 ?? DocumentCodec.BuildSelectColumns(schema, "t0");
        var keyOrdinal = projection is not null
            ? projection.SelectColumnCount
            : plan.Compiled?.SelectColumnCount ?? DocumentCodec.SelectColumnCount(schema);
        var tallies = request is { IncludeTotal: true, Where: not null, Cursor: null } && (plan.Compiled is not null ? MatchTally.Counts(plan.Compiled, plan.Keys) : MatchTally.Counts(schema, plan.Keys));
        var orderBy = QueryCompiler.OrderBySql(tallies ? MatchTally.Wrap(plan.Keys) : QueryCompiler.ShouldSuppressIdIndexScan(plan.Schema, plan.Compiled, request, plan.Keys) ? QueryCompiler.SuppressIdIndexScan(plan.Keys) : plan.Keys);
        var sql = $"SELECT {selectCols}, {QueryCompiler.KeyColumnsSql(plan.Keys)} FROM {table} t0 WHERE {predicate} ORDER BY {orderBy} LIMIT @_limit OFFSET @_offset;";
        MatchTally.Start();
        var fetched = ExecutePagedQueryRaw(db, state, sql, queryParams, schema, plan.Compiled, projection, request.Limit, keyOrdinal, plan.Keys.Count);
        return tallies && MatchTally.Matched > 0 && fetched is PagedRows rows ? rows with { Matched = MatchTally.Matched } : fetched;
    }

    private static FetchPagedOutcome ExecutePagedQueryRaw(
        sqlite3 db, RawHandleState? state, string sql, List<(string Name, object? Value)> parameters,
        CollectionDefinition schema, CompiledCollection? compiled, ProjectedSelectPlan? projection,
        int limit, int keyOrdinal, int keyCount)
    {
        if (SqliteRaw.RentStatement(db, state, sql, out var lease) is { } prepErr) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, parameters);
            var rc = DocumentCodec.ReadRowsBatchRaw(schema, compiled, projection, stmt, lease.StmtPtr, limit, limit, keyOrdinal, keyCount, null, out var docs, out var lastKeys, out _, useFastStep: state is { HasProgressHandler: false });
            if (rc != raw.SQLITE_DONE) { return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc))); }
            healthy = true;
            return new PagedRows(docs, lastKeys);
        }
        finally { lease.Return(healthy); }
    }

    private static async ValueTask<QueryDocumentsOutcome> FinalizeQueryRowsAsync(
        ReadScope scope, QueryPlan plan, PagedRows paged, QueryRequest request, long total,
        bool alreadyProjected, Dictionary<string, CollectionDefinition> schemas, CompiledSchemaCatalog? catalog, CancellationToken cancellationToken)
    {
        var nextCursor = paged.LastKeys is not null ? QueryCompiler.EncodeCursor(plan.Keys, paged.LastKeys) : null;
        if (request.Include is { Count: > 0 } includes && paged.Docs.Count > 0)
        {
            return await HydrateIncludesAsync(scope, plan.Schema, paged.Docs, includes, schemas, cancellationToken, catalog).ConfigureAwait(false) switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(alreadyProjected ? expanded : ProjectSelect(expanded, request.Select, includes), total, request.Limit, request.Offset, nextCursor),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }
        var items = alreadyProjected ? paged.Docs : ProjectSelect(paged.Docs, request.Select, request.Include);
        return new QueryResponse(items, total, request.Limit, request.Offset, nextCursor);
    }

    private static StorageFailure EnrichQueryTimeout(StorageFailure failure, string collection, QueryRequest req, string path, long started) => failure.Kind is StorageTimedOut t ? QueryTimedOut(t.Budget, collection, req, path, started) : failure;
    private static StorageFailure QueryTimedOut(TimeSpan budget, string collection, QueryRequest req, string path, long started) => new($"The operation exceeded its {(long)budget.TotalMilliseconds} ms time budget and was stopped (collection={collection}, path={path}, elapsedMs={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}, where={(req.Where is null ? "none" : $"{req.Where.Op}:{CountFilterNodes(req.Where)}")}, fields={FormatFilterFields(req.Where)}{(req.Where is { Op: FilterOperator.In or FilterOperator.NotIn, Value: { ValueKind: System.Text.Json.JsonValueKind.Array } arr } ? $", in={arr.GetArrayLength()}" : string.Empty)}, sort={(req.Sort is not { Count: > 0 } ? "default" : string.Join(',', req.Sort.Take(3).Select(static s => $"{s?.Field}:{(s?.Direction == SortDirection.Desc ? "desc" : "asc")}")))}, limit={req.Limit}, offset={req.Offset}, cursor={req.Cursor is not null}, includeTotal={req.IncludeTotal}, select={req.Select?.Count ?? 0}, include={req.Include?.Count ?? 0}).", new StorageTimedOut(budget));
    private static int CountFilterNodes(FilterNode? node, int depth = 0) { if (node is null || depth > 16) { return 0; } var n = 1; if (node.Children is { } c) { for (var i = 0; i < c.Count; i++) { n += CountFilterNodes(c[i], depth + 1); } } if (node.RelationFilter is { } r) { n += CountFilterNodes(r, depth + 1); } return n; }
    private static string FormatFilterFields(FilterNode? root) { if (root is null) { return "none"; } var names = new List<string>(3); CollectFilterFields(root, names, 0); return names.Count == 0 ? "none" : string.Join(',', names); }
    private static void CollectFilterFields(FilterNode? node, List<string> names, int depth) { if (node is null || depth > 16 || names.Count >= 3) { return; } if (node.Field is { } f && Identifiers.IsValidFieldPath(f) && !names.Contains(f, StringComparer.Ordinal)) { names.Add(f); } if (node.Fields is { } fs) { for (var i = 0; i < fs.Count && names.Count < 3; i++) { if (fs[i] is { } tf && Identifiers.IsValidFieldPath(tf) && !names.Contains(tf, StringComparer.Ordinal)) { names.Add(tf); } } } if (node.Children is { } c) { for (var i = 0; i < c.Count && names.Count < 3; i++) { CollectFilterFields(c[i], names, depth + 1); } } if (node.RelationFilter is { } r && names.Count < 3) { CollectFilterFields(r, names, depth + 1); } }
}
