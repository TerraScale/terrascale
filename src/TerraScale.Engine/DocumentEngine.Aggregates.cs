using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxRetainedAggSlicesCapacity = 1024;

    [ThreadStatic]
    private static List<(int Start, int Length)>? _aggSlices;

    private readonly record struct AggregateColumn(string Output, string Sql, bool IsBool, bool IsMetric);

    private static List<(int Start, int Length)> AcquireAggSlices()
    {
        var list = _aggSlices;
        if (list is null) { return new List<(int Start, int Length)>(16); }
        _aggSlices = null;
        return list;
    }

    private static void ReleaseAggSlices(List<(int Start, int Length)> list)
    {
        list.Clear();
        if (list.Capacity <= MaxRetainedAggSlicesCapacity) { _aggSlices = list; }
    }

    private static readonly AggregateRequest EmptyCountAggregateRequest = new();

    public ValueTask<CountDocumentsOutcome> CountDocumentsAsync(
        string databaseKey, string collectionName, FilterNode? where = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collectionName)) { return ValueTask.FromResult<CountDocumentsOutcome>(new EngineValidationFailure("Aggregate request and collection are required.")); }
        if (!cancellationToken.IsCancellationRequested && TryRentFastRawHandle(databaseKey, out var rawHot))
        {
            using (rawHot)
            {
                if (rawHot.Slot.Catalog is { } fastCatalog && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                {
                    var ended = false;
                    try
                    {
                        var result = ExecuteCountSync(rawHot.Handle, rawHot.State, collectionName, where, fastCatalog, cancellationToken);
                        ended = true;
                        if (EndFastDeadline(rawHot.State)) { return ValueTask.FromResult<CountDocumentsOutcome>(StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout)); }
                        if (result is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<CountDocumentsOutcome>(cancellationToken); }
                        return ValueTask.FromResult(result);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<CountDocumentsOutcome>(cancellationToken); }
                    finally { if (!ended) { _ = EndFastDeadline(rawHot.State); } }
                }
            }
        }
        return CountDocumentsSlowAsync(databaseKey, collectionName, where, cancellationToken);
    }

    private async ValueTask<CountDocumentsOutcome> CountDocumentsSlowAsync(
        string databaseKey, string collectionName, FilterNode? where, CancellationToken cancellationToken)
    {
        var counted = await AggregateAsync(databaseKey, collectionName, where is null ? EmptyCountAggregateRequest : new AggregateRequest(Where: where), cancellationToken).ConfigureAwait(false);
        return counted switch
        {
            AggregateResponse { Rows: [var row] } when row.TryGetValue("count", out var count) && count.TryGetInt64(out var total) => total,
            AggregateResponse { Rows.Count: 0 } => 0L,
            AggregateResponse => new StorageFailure("Expected one count from the collection aggregate."),
            CollectionNotFound nf => nf,
            EngineValidationFailure v => v,
            StorageFailure failure => failure,
        };
    }

    private static CountDocumentsOutcome ExecuteCountSync(
        sqlite3 db, RawHandleState state, string collectionName, FilterNode? where, CompiledSchemaCatalog catalog, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
        if (where is null) { return ExecuteSimpleCountScalar(db, state, compiled.CountAllSql, 0, default, default, default, default, cancellationToken); }
        if (compiled.TryMatchSimpleAggregate(new AggregateRequest(Where: where), out var simplePlan, out var filterCount, out var v0, out var v1, out var v2, out var v3))
        {
            return ExecuteSimpleCountScalar(db, state, simplePlan.Sql, filterCount, v0, v1, v2, v3, cancellationToken);
        }
        var whereOutcome = QueryCompiler.CompileWhere(compiled.Schema, where, catalog.Schemas, "t0");
        if (whereOutcome is QueryCompileError whereErr) { return new EngineValidationFailure(whereErr.Message); }
        var compiledWhere = whereOutcome switch { CompiledWhere w => w, QueryCompileError => default };
        var sql = $"SELECT COUNT(*) FROM {compiled.QuotedTable} t0 WHERE {compiledWhere.Sql};";
        return TryExecuteScalarInt64NamedRaw(db, state, sql, compiledWhere.Parameters, out var total, out var err) ? total : err;
    }

    private static CountDocumentsOutcome ExecuteSimpleCountScalar(
        sqlite3 db, RawHandleState state, string sql, int filterCount,
        SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3, CancellationToken cancellationToken)
    {
        var useFastStep = !state.HasProgressHandler;
        if (state.IsExclusiveHot)
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr)
            { return bErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); }
            var resetDone = false;
            try { return StepCountScalar(db, stmt, pStmt, filterCount, v0, v1, v2, v3, useFastStep, cancellationToken, out resetDone); }
            finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
        }
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: true) is { } prepErr)
        { return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
        var healthy = false; var wasReset = false;
        try { var outcome = StepCountScalar(db, lease.Stmt!, lease.StmtPtr, filterCount, v0, v1, v2, v3, useFastStep, cancellationToken, out wasReset); healthy = wasReset; return outcome; }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static CountDocumentsOutcome StepCountScalar(
        sqlite3 db, sqlite3_stmt stmt, nint pStmt, int filterCount,
        SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3, bool useFastStep, CancellationToken cancellationToken, out bool resetDone)
    {
        resetDone = false;
        Span<byte> bindScratch = stackalloc byte[512];
        if (filterCount > 0) { BindSimpleFilter(stmt, pStmt, filterCount, v0, v1, v2, v3, bindScratch); }
        var rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt);
        if (rc == raw.SQLITE_ROW) { var total = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, 0) : raw.sqlite3_column_int64(stmt, 0); resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK; return total; }
        if (rc == raw.SQLITE_DONE) { resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK; return 0L; }
        if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
        var mapped = SqliteRaw.MapError(db, rc);
        return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
    }

    public ValueTask<AggregateDocumentsOutcome> AggregateAsync(
        string databaseKey, string collectionName, AggregateRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(collectionName)) { return ValueTask.FromResult<AggregateDocumentsOutcome>(new EngineValidationFailure("Aggregate request and collection are required.")); }

        if (!cancellationToken.IsCancellationRequested)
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
                            fastCatalog.TryGetCollection(collectionName, out var fastCompiled);
                            var result = ExecuteAggregateSync(rawHot.Handle, rawHot.State, collectionName, request, fastCatalog.Schemas, fastCompiled, cancellationToken);
                            ended = true;
                            if (EndFastDeadline(rawHot.State)) { return ValueTask.FromResult<AggregateDocumentsOutcome>(StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout)); }
                            if (result is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<AggregateDocumentsOutcome>(cancellationToken); }
                            return ValueTask.FromResult(result);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<AggregateDocumentsOutcome>(cancellationToken); }
                        finally { if (!ended) { _ = EndFastDeadline(rawHot.State); } }
                    }
                }
            }
            if (TryRentHotConnection(databaseKey, out var hot)) { return AggregateWithHotAsync(hot, databaseKey, collectionName, request, cancellationToken); }
        }

        return AggregateSlowAsync(databaseKey, collectionName, request, cancellationToken);
    }

    public ValueTask<DirectJsonReadOutcome> WriteAggregateJsonAsync(
        string databaseKey, string collectionName, AggregateRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(collectionName)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new EngineValidationFailure("Aggregate request and collection are required.")); }
        if (request.Explain || request.Numbers != AggregateNumbers.Json) { return WriteAggregateJsonFallbackAsync(databaseKey, collectionName, request, destination, cancellationToken); }
        if (!cancellationToken.IsCancellationRequested && TryRentFastRawHandle(databaseKey, out var rawHot))
        {
            using (rawHot)
            {
                if (rawHot.Slot.Catalog is { } fastCatalog)
                {
                    if (!fastCatalog.TryGetCollection(collectionName, out var fastCompiled)) { return ValueTask.FromResult<DirectJsonReadOutcome>(new CollectionNotFound(collectionName)); }
                    if (BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                    {
                        var ended = false;
                        try
                        {
                            var direct = fastCompiled.TryMatchSimpleAggregate(request, out var aggPlan, out var filterCount, out var v0, out var v1, out var v2, out var v3)
                                ? WriteSimpleAggregateJsonSync(rawHot.Handle, rawHot.State, aggPlan, filterCount, v0, v1, v2, v3, destination, cancellationToken)
                                : WriteAggregateComplexDirectSync(rawHot.Handle, rawHot.State, fastCompiled.Schema, request, fastCatalog.Schemas, destination, cancellationToken);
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

        return WriteAggregateJsonFallbackAsync(databaseKey, collectionName, request, destination, cancellationToken);
    }

    private async ValueTask<DirectJsonReadOutcome> WriteAggregateJsonFallbackAsync(
        string databaseKey, string collectionName, AggregateRequest request, IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        var outcome = await AggregateAsync(databaseKey, collectionName, request, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AggregateResponse resp => WriteAggregateResponseDirectOutcome(destination, resp),
            CollectionNotFound nf => nf,
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static DirectJsonReadOutcome WriteAggregateResponseDirectOutcome(IBufferWriter<byte> destination, AggregateResponse resp)
    {
        if (resp.Plan is not null || resp.Numbers == AggregateNumbers.Text) { return WriteAnnotatedAggregate(destination, resp); }
        if (!AggregateResponseJsonConverter.TryWriteDirect(destination, resp))
        {
            if (destination is ArrayBufferWriter<byte> abw)
            {
                var fast = EngineJson.AcquireFastWriter(abw);
                try { fast.WriteStartObject(); fast.WritePropertyName("rows"u8); AggregateRowsJsonConverter.WriteRows(fast, resp.Rows); fast.WriteEndObject(); fast.Flush(); }
                finally { EngineJson.ReleaseFastWriter(fast); }
            }
            else
            {
                using var writer = new Utf8JsonWriter(destination, EngineJson.FastWriterOptions);
                writer.WriteStartObject(); writer.WritePropertyName("rows"u8); AggregateRowsJsonConverter.WriteRows(writer, resp.Rows); writer.WriteEndObject(); writer.Flush();
            }
        }
        return new DirectJsonWritten(resp.Rows?.Count ?? 0);
    }

    private async ValueTask<AggregateDocumentsOutcome> AggregateWithHotAsync(
        HotConnLease hot, string databaseKey, string collectionName, AggregateRequest request, CancellationToken cancellationToken)
    {
        using (hot)
        {
            return await WithinDeadlineAsync<AggregateDocumentsOutcome>(
                hot.Connection, SqliteAdapter.ReadCommandTimeout,
                token => LoadAndAggregateAsync(databaseKey, new ReadScope(hot.Connection, null, token), collectionName, request, token),
                static budget => StorageFailure.TimedOut(budget), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<AggregateDocumentsOutcome> AggregateSlowAsync(
        string databaseKey, string collectionName, AggregateRequest request, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunSingleReadAsync<AggregateDocumentsOutcome>(
                connScope, scope => LoadAndAggregateAsync(databaseKey, scope, collectionName, request, scope.Token), static failure => failure, useDeadline: true, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new AggregateResponse([]),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<AggregateDocumentsOutcome> LoadAndAggregateAsync(
        string databaseKey, ReadScope scope, string collectionName, AggregateRequest request, CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => ExecuteAggregateCatalogSync(scope, collectionName, request, catalog, cancellationToken),
        };
    }

    private static AggregateDocumentsOutcome ExecuteAggregateCatalogSync(
        ReadScope scope, string collectionName, AggregateRequest request, CompiledSchemaCatalog catalog, CancellationToken cancellationToken)
    {
        var db = SqliteRaw.GetHandle(scope.Conn);
        catalog.TryGetCollection(collectionName, out var compiled);
        return ExecuteAggregateSync(db, SqliteAdapter.GetPooledHandleState(db), collectionName, request, catalog.Schemas, compiled, cancellationToken);
    }

    private static AggregateDocumentsOutcome ExecuteAggregateSync(
        ReadScope scope, string collectionName, AggregateRequest request, Dictionary<string, CollectionDefinition> schemas, CancellationToken cancellationToken)
    {
        var db = SqliteRaw.GetHandle(scope.Conn);
        return ExecuteAggregateSync(db, SqliteAdapter.GetPooledHandleState(db), collectionName, request, schemas, compiled: null, cancellationToken);
    }

    private static AggregateDocumentsOutcome ExecuteAggregateSync(
        sqlite3 db, RawHandleState? state, string collectionName, AggregateRequest request,
        Dictionary<string, CollectionDefinition> schemas, CompiledCollection? compiled, CancellationToken cancellationToken)
    {
        if (compiled is not null)
        {
            if (compiled.TryMatchSimpleAggregate(request, out var simplePlan, out var filterCount, out var v0, out var v1, out var v2, out var v3))
            {
                return RunSimpleAggregatePlan(db, state, simplePlan, filterCount, v0, v1, v2, v3, cancellationToken);
            }
        }
        else if (!schemas.ContainsKey(collectionName))
        {
            return new CollectionNotFound(collectionName);
        }

        var schema = compiled?.Schema ?? schemas[collectionName];
        if (PrepareAggregateSql(schema, request, schemas, out var compiledWhere, out var columns, out var sql) is { } validationError)
        {
            return validationError;
        }

        var result = RunAggregateSql(db, state, compiledWhere, columns, sql, request.Numbers == AggregateNumbers.Text, cancellationToken);
        if (result is AggregateResponse plain && request.Numbers == AggregateNumbers.Text) { result = plain with { Numbers = AggregateNumbers.Text }; }
        return request.Explain && result is AggregateResponse answered ? AttachExplain(db, schema, request, sql, answered) : result;
    }

    private static EngineValidationFailure? PrepareAggregateSql(
        CollectionDefinition schema, AggregateRequest request, Dictionary<string, CollectionDefinition> schemas,
        out CompiledWhere compiledWhere, out List<AggregateColumn> columns, out string sql)
    {
        compiledWhere = default; columns = null!; sql = string.Empty;
        var metrics = request.Metrics is { Count: > 0 } m ? m : [new AggregateMetric("count", AggregateFunction.Count)];
        var groupBy = request.GroupBy ?? [];
        if (groupBy.Count > QueryLimits.MaxGroupBy) { return new EngineValidationFailure($"GroupBy accepts at most {QueryLimits.MaxGroupBy} fields."); }
        if (metrics.Count > QueryLimits.MaxMetrics) { return new EngineValidationFailure($"Aggregate accepts at most {QueryLimits.MaxMetrics} metrics."); }

        columns = new List<AggregateColumn>(groupBy.Count + metrics.Count);
        var groupParts = new List<string>(groupBy.Count);
        var seenOutputs = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < groupBy.Count; i++)
        {
            var field = groupBy[i];
            if (string.IsNullOrWhiteSpace(field)) { return new EngineValidationFailure($"GroupBy entry {i} must name a field."); }
            if (!seenOutputs.Add(field)) { return new EngineValidationFailure($"GroupBy field '{field}' is duplicated."); }
            switch (SchemaCompiler.ResolveFieldExpression(schema, field, "t0"))
            {
                case FieldExpression expr:
                    columns.Add(new AggregateColumn(field, expr.Sql, QueryCompiler.DeclaredType(schema, field) == FieldType.Bool, IsMetric: false));
                    groupParts.Add(expr.Sql);
                    break;
                case FieldPathError err:
                    return new EngineValidationFailure($"GroupBy {err.Message}");
            }
        }

        for (var i = 0; i < metrics.Count; i++)
        {
            if (AddMetric(schema, metrics[i], i, seenOutputs, columns) is { } failed) { return failed; }
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        if (whereOutcome is QueryCompileError whereErr) { return new EngineValidationFailure(whereErr.Message); }
        compiledWhere = whereOutcome switch { CompiledWhere w => w, QueryCompileError => default };

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var groupSql = groupParts.Count == 1 ? string.Concat(" GROUP BY ", groupParts[0]) : groupParts.Count > 1 ? $" GROUP BY {string.Join(", ", groupParts)}" : string.Empty;
        var orderSql = groupParts.Count == 1 ? string.Concat(" ORDER BY ", groupParts[0]) : groupParts.Count > 1 ? $" ORDER BY {string.Join(", ", groupParts)}" : string.Empty;
        string selectSql;
        if (columns.Count == 1) { selectSql = columns[0].Sql; }
        else if (columns.Count == 2) { selectSql = string.Concat(columns[0].Sql, ", ", columns[1].Sql); }
        else
        {
            var sb = new StringBuilder();
            for (var i = 0; i < columns.Count; i++) { if (i > 0) { sb.Append(", "); } sb.Append(columns[i].Sql); }
            selectSql = sb.ToString();
        }
        sql = $"SELECT {selectSql} FROM {table} t0 WHERE {compiledWhere.Sql}{groupSql}{orderSql} LIMIT {QueryLimits.MaxAggregateRows + 1};";
        return null;
    }

    private static EngineValidationFailure? AddMetric(
        CollectionDefinition schema, AggregateMetric? metric, int index, HashSet<string> seenOutputs, List<AggregateColumn> columns)
    {
        if (metric is null || string.IsNullOrWhiteSpace(metric.As)) { return new EngineValidationFailure($"Metric {index} requires an alias."); }
        if (!Identifiers.IsValidName(metric.As)) { return new EngineValidationFailure($"Metric alias '{metric.As}' is invalid."); }
        if (!Enum.IsDefined(metric.Function)) { return new EngineValidationFailure($"Metric '{metric.As}' has an unsupported function."); }
        if (!seenOutputs.Add(metric.As)) { return new EngineValidationFailure($"Metric alias '{metric.As}' collides with another output column."); }
        if (metric.Function == AggregateFunction.Count && string.IsNullOrEmpty(metric.Field))
        {
            columns.Add(new AggregateColumn(metric.As, "COUNT(*)", IsBool: false, IsMetric: true));
            return null;
        }
        if (string.IsNullOrWhiteSpace(metric.Field)) { return new EngineValidationFailure($"Metric '{metric.As}' requires a field."); }

        var function = metric.Function switch
        {
            AggregateFunction.Count => "COUNT",
            AggregateFunction.Sum => "SUM",
            AggregateFunction.Avg => "AVG",
            AggregateFunction.Min => "MIN",
            _ => "MAX",
        };
        var resolved = SchemaCompiler.ResolveFieldExpression(schema, metric.Field, "t0");
        switch (resolved)
        {
            case FieldExpression expr:
                columns.Add(new AggregateColumn(metric.As, $"{function}({expr.Sql})", IsBool: false, IsMetric: true));
                return null;
            case FieldPathError err:
                return new EngineValidationFailure($"Metric '{metric.As}': {err.Message}");
        }
        return null;
    }

    private static bool IsAggregateIntegerOverflow(int rc, SqliteWriteOutcome mapped) =>
        rc == raw.SQLITE_ERROR && mapped is SqliteStorageFailure { Detail: "integer overflow" };

    private static EngineValidationFailure AggregateOverflow() =>
        new("Aggregate result exceeds the supported numeric range. Narrow the filter or group the data.");

    private static DirectJsonReadOutcome WriteSimpleAggregateJsonSync(
        sqlite3 db, RawHandleState state, CompiledSimpleAggregatePlan plan,
        int filterCount, SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3,
        IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SqliteRaw.BorrowExclusiveStatement(db, state, plan.Sql, out var stmt, out var pStmt, skipClearBindings: true) is { } prepErr)
        {
            return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var resetDone = false;
        try
        {
            Span<byte> bindScratch = stackalloc byte[512];
            if (filterCount > 0) { BindSimpleFilter(stmt, pStmt, filterCount, v0, v1, v2, v3, bindScratch); }
            return WriteAggregateRowsDirectCore(db, stmt, pStmt, state is { HasProgressHandler: false }, plan.KeyPrefixesUtf8, plan.IsBool, destination, cancellationToken, out resetDone);
        }
        finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, plan.Sql); } }
    }

    private static DirectJsonReadOutcome WriteAggregateComplexDirectSync(
        sqlite3 db, RawHandleState? state, CollectionDefinition schema, AggregateRequest request,
        Dictionary<string, CollectionDefinition> schemas, IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (PrepareAggregateSql(schema, request, schemas, out var compiledWhere, out var columns, out var sql) is { } validationError) { return validationError; }
        var keyPrefixes = new byte[columns.Count][];
        var isBool = new bool[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            keyPrefixes[i] = CompiledCollection.BuildKeyPrefixUtf8(JsonEncodedText.Encode(columns[i].Output).EncodedUtf8Bytes, i == 0);
            isBool[i] = columns[i].IsBool;
        }
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: compiledWhere.Parameters.Count == 0) is { } prepErr)
        {
            return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }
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
                if (compiledWhere.Parameters.Count > 0) { SqliteRaw.BindNamedParameters(stmt, pStmt, compiledWhere.Parameters); }
                var outcome = WriteAggregateRowsDirectCore(db, stmt, pStmt, state is { HasProgressHandler: false }, keyPrefixes, isBool, destination, cancellationToken, out wasReset);
                healthy = wasReset;
                return outcome;
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static DirectJsonReadOutcome WriteAggregateRowsDirectCore(
        sqlite3 db, sqlite3_stmt stmt, nint pStmt, bool useFastStep, byte[][] keyPrefixes, bool[] isBool,
        IBufferWriter<byte> destination, CancellationToken cancellationToken, out bool resetDone)
    {
        resetDone = false;
        var dst = destination.GetSpan(512);
        "{\"rows\":["u8.CopyTo(dst);
        var pos = 9;
        var rowCount = 0;
        int rc;
        while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
        {
            if (rowCount >= QueryLimits.MaxAggregateRows)
            {
                resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
                return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
            }
            if (rowCount > 0) { EnsureAggSpan(destination, ref dst, ref pos, 2); dst[pos++] = (byte)','; }
            else { EnsureAggSpan(destination, ref dst, ref pos, 1); }
            dst[pos++] = (byte)'{';
            if (!TryWriteAggregateRowDirect(stmt, pStmt, keyPrefixes, isBool, destination, ref dst, ref pos)) { return AggregateOverflow(); }
            EnsureAggSpan(destination, ref dst, ref pos, 1);
            dst[pos++] = (byte)'}';
            rowCount++;
        }
        if (rc == raw.SQLITE_DONE) { resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK; }
        else
        {
            if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
            var mapped = SqliteRaw.MapError(db, rc);
            if (IsAggregateIntegerOverflow(rc, mapped)) { return AggregateOverflow(); }
            return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
        }
        EnsureAggSpan(destination, ref dst, ref pos, 2);
        dst[pos++] = (byte)']';
        dst[pos++] = (byte)'}';
        destination.Advance(pos);
        return new DirectJsonWritten(rowCount);
    }

    private static void BindSimpleFilter(
        sqlite3_stmt stmt, nint pStmt, int filterCount, SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3, Span<byte> scratch)
    {
        if (pStmt != 0)
        {
            var offset = 0;
            v0.BindNative(pStmt, 1, scratch, ref offset);
            if (filterCount > 1) { v1.BindNative(pStmt, 2, scratch, ref offset); }
            if (filterCount > 2) { v2.BindNative(pStmt, 3, scratch, ref offset); }
            if (filterCount > 3) { v3.BindNative(pStmt, 4, scratch, ref offset); }
            return;
        }
        BindSimpleScalar(stmt, 1, v0);
        if (filterCount > 1) { BindSimpleScalar(stmt, 2, v1); }
        if (filterCount > 2) { BindSimpleScalar(stmt, 3, v2); }
        if (filterCount > 3) { BindSimpleScalar(stmt, 4, v3); }
    }

    private static AggregateDocumentsOutcome RunSimpleAggregatePlan(
        sqlite3 db, RawHandleState? state, CompiledSimpleAggregatePlan plan,
        int filterCount, SimpleScalarValue v0, SimpleScalarValue v1, SimpleScalarValue v2, SimpleScalarValue v3, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true })
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, plan.Sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr)
            { return bErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr)); }
            var resetDone = false;
            try { Span<byte> bindScratch = stackalloc byte[512]; if (filterCount > 0) { BindSimpleFilter(stmt, pStmt, filterCount, v0, v1, v2, v3, bindScratch); } return ReadSimpleAggregateRowsSlab(db, stmt, pStmt, useFastStep, plan, cancellationToken, out resetDone); }
            finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, plan.Sql); } }
        }
        if (SqliteRaw.RentStatement(db, state, plan.Sql, out var lease, skipClearBindings: true) is { } prepErr)
        { return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr)); }
        var healthy = false; var wasReset = false;
        try
        {
            var stmt = lease.Stmt!; var pStmt = lease.StmtPtr; var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                Span<byte> bindScratch = stackalloc byte[512];
                if (filterCount > 0) { BindSimpleFilter(stmt, pStmt, filterCount, v0, v1, v2, v3, bindScratch); }
                var outcome = ReadSimpleAggregateRowsSlab(db, stmt, pStmt, useFastStep, plan, cancellationToken, out wasReset);
                healthy = wasReset; return outcome;
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static AggregateDocumentsOutcome ReadSimpleAggregateRowsSlab(
        sqlite3 db, sqlite3_stmt stmt, nint pStmt, bool useFastStep, CompiledSimpleAggregatePlan plan, CancellationToken cancellationToken, out bool resetDone)
    {
        resetDone = false;
        var keyPrefixes = plan.KeyPrefixesUtf8;
        var isBool = plan.IsBool;
        var buffer = EngineJson.AcquireBuffer();
        var slices = AcquireAggSlices();
        try
        {
            var dst = buffer.GetSpan(512);
            var pos = 0;
            int rc;

            while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if (slices.Count >= QueryLimits.MaxAggregateRows)
                {
                    resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
                    return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
                }
                var sliceStart = buffer.WrittenCount + pos;
                EnsureAggSpan(buffer, ref dst, ref pos, 1);
                dst[pos++] = (byte)'{';
                if (!TryWriteAggregateRowDirect(stmt, pStmt, keyPrefixes, isBool, buffer, ref dst, ref pos)) { return AggregateOverflow(); }
                EnsureAggSpan(buffer, ref dst, ref pos, 1);
                dst[pos++] = (byte)'}';
                slices.Add((sliceStart, (buffer.WrittenCount + pos) - sliceStart));
            }
            if (rc == raw.SQLITE_DONE) { resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK; }

            if (rc != raw.SQLITE_DONE)
            {
                if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
                var mapped = SqliteRaw.MapError(db, rc);
                if (IsAggregateIntegerOverflow(rc, mapped)) { return AggregateOverflow(); }
                return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
            }

            if (pos > 0) { buffer.Advance(pos); }
            var count = slices.Count;
            if (count == 0) { return new AggregateResponse([]); }

            var slab = buffer.WrittenSpan.ToArray();
            var rows = new List<IReadOnlyDictionary<string, JsonElement>>(count);
            for (var i = 0; i < count; i++)
            {
                var (start, length) = slices[i];
                rows.Add(new RawJsonDocumentData(slab, start, length));
            }
            return new AggregateResponse(rows);
        }
        finally { ReleaseAggSlices(slices); EngineJson.ReleaseBuffer(buffer); }
    }

    private static bool TryWriteAggregateRowDirect(
        sqlite3_stmt stmt, nint pStmt, byte[][] keyPrefixes, bool[] isBool, IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos)
    {
        for (var i = 0; i < keyPrefixes.Length; i++)
        {
            var prefix = keyPrefixes[i];
            var colType = pStmt != 0 ? NativeSqlite.ColumnType(pStmt, i) : raw.sqlite3_column_type(stmt, i);
            if (colType == raw.SQLITE_NULL)
            {
                EnsureAggSpan(destination, ref dst, ref pos, prefix.Length + 4);
                CopyAggBytes(dst, ref pos, prefix); CopyAggBytes(dst, ref pos, "null"u8);
            }
            else if (colType == raw.SQLITE_INTEGER)
            {
                var v = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, i) : raw.sqlite3_column_int64(stmt, i);
                if (isBool[i])
                {
                    ReadOnlySpan<byte> lit = v != 0 ? "true"u8 : "false"u8;
                    EnsureAggSpan(destination, ref dst, ref pos, prefix.Length + lit.Length);
                    CopyAggBytes(dst, ref pos, prefix); CopyAggBytes(dst, ref pos, lit);
                }
                else
                {
                    EnsureAggSpan(destination, ref dst, ref pos, prefix.Length + 21);
                    CopyAggBytes(dst, ref pos, prefix);
                    if (!Utf8Formatter.TryFormat(v, dst.Slice(pos), out var n)) { throw new UnreachableException(); }
                    pos += n;
                }
            }
            else if (colType == raw.SQLITE_FLOAT)
            {
                var d = pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, i) : raw.sqlite3_column_double(stmt, i);
                if (!TryWriteAggDouble(destination, ref dst, ref pos, prefix, d)) { return false; }
            }
            else
            {
                var span = pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, i) : raw.sqlite3_column_blob(stmt, i);
                WriteAggUtf8String(destination, ref dst, ref pos, prefix, span);
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureAggSpan(IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos, int needed)
    {
        if (dst.Length - pos < needed) { if (pos > 0) { destination.Advance(pos); pos = 0; } dst = destination.GetSpan(Math.Max(needed, 512)); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyAggBytes(Span<byte> dst, ref int pos, ReadOnlySpan<byte> src) { src.CopyTo(dst.Slice(pos)); pos += src.Length; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryWriteAggDouble(IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos, byte[] prefix, double val)
    {
        if (!double.IsFinite(val)) { return false; }
        EnsureAggSpan(destination, ref dst, ref pos, prefix.Length + 32);
        CopyAggBytes(dst, ref pos, prefix);
        if (!Utf8Formatter.TryFormat(val, dst.Slice(pos), out var n)) { return false; }
        pos += n;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteAggUtf8String(IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos, byte[] prefix, ReadOnlySpan<byte> span)
    {
        if (!span.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes))
        {
            EnsureAggSpan(destination, ref dst, ref pos, prefix.Length + span.Length + 2);
            CopyAggBytes(dst, ref pos, prefix);
            dst[pos++] = (byte)'"';
            CopyAggBytes(dst, ref pos, span);
            dst[pos++] = (byte)'"';
            return;
        }
        EnsureAggSpan(destination, ref dst, ref pos, prefix.Length);
        CopyAggBytes(dst, ref pos, prefix);
        destination.Advance(pos);
        pos = 0;
        WriteAggEscapedString(destination, span);
        dst = destination.GetSpan(512);
    }

    private static void WriteAggEscapedString(IBufferWriter<byte> destination, ReadOnlySpan<byte> strVal)
    {
        if (destination is ArrayBufferWriter<byte> abw)
        {
            var writer = EngineJson.AcquireFastWriter(abw);
            try { writer.WriteStringValue(strVal); writer.Flush(); }
            finally { EngineJson.ReleaseFastWriter(writer); }
            return;
        }
        var temp = EngineJson.AcquireBuffer();
        var tempWriter = EngineJson.AcquireFastWriter(temp);
        try
        {
            tempWriter.WriteStringValue(strVal);
            tempWriter.Flush();
            var written = temp.WrittenSpan;
            if (!written.IsEmpty) { written.CopyTo(destination.GetSpan(written.Length)); destination.Advance(written.Length); }
        }
        finally { EngineJson.ReleaseFastWriter(tempWriter); EngineJson.ReleaseBuffer(temp); }
    }

    private static AggregateDocumentsOutcome RunAggregateSql(
        sqlite3 db, RawHandleState? state, CompiledWhere compiled,
        List<AggregateColumn> columns, string sql, bool wholeAsText, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prepErr = SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: compiled.Parameters.Count == 0);
        if (prepErr is { } err) { return err is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(err)); }

        var healthy = false; var wasReset = false;
        var buffer = EngineJson.AcquireBuffer(); var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            var stmt = lease.Stmt!; var pStmt = lease.StmtPtr; var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                if (compiled.Parameters.Count > 0) { SqliteRaw.BindNamedParameters(stmt, pStmt, compiled.Parameters); }
                var useFastStep = state is { HasProgressHandler: false };
                var rows = new List<IReadOnlyDictionary<string, JsonElement>>(16);
                int rc;
                while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    if (rows.Count >= QueryLimits.MaxAggregateRows)
                    {
                        if (pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                        healthy = true;
                        return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
                    }
                    var row = ReadAggregateRowRaw(columns, stmt, pStmt, buffer, writer, wholeAsText);
                    if (row is null) { return AggregateOverflow(); }
                    rows.Add(row);
                }
                if (rc == raw.SQLITE_DONE && pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                if (rc != raw.SQLITE_DONE)
                {
                    if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
                    var mapped = SqliteRaw.MapError(db, rc);
                    if (IsAggregateIntegerOverflow(rc, mapped)) { return AggregateOverflow(); }
                    return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
                }
                healthy = true;
                return new AggregateResponse(rows);
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(buffer); lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static RawJsonDocumentData? ReadAggregateRowRaw(
        List<AggregateColumn> columns, sqlite3_stmt stmt, nint pStmt, ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer, bool wholeAsText)
    {
        buffer.ResetWrittenCount();
        writer.Reset(buffer);
        writer.WriteStartObject();
        var count = columns.Count;
        for (var i = 0; i < count; i++)
        {
            var col = columns[i];
            writer.WritePropertyName(col.Output);
            var colType = pStmt != 0 ? NativeSqlite.ColumnType(pStmt, i) : raw.sqlite3_column_type(stmt, i);
            if (colType == raw.SQLITE_NULL) { writer.WriteNullValue(); }
            else if (colType == raw.SQLITE_INTEGER)
            {
                var v = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, i) : raw.sqlite3_column_int64(stmt, i);
                if (col.IsBool) { writer.WriteBooleanValue(v != 0); } else if (wholeAsText && col.IsMetric) { writer.WriteStringValue(v.ToString(System.Globalization.CultureInfo.InvariantCulture)); } else { writer.WriteNumberValue(v); }
            }
            else if (colType == raw.SQLITE_FLOAT)
            {
                var value = pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, i) : raw.sqlite3_column_double(stmt, i);
                if (!double.IsFinite(value)) { return null; }
                writer.WriteNumberValue(value);
            }
            else { writer.WriteStringValue(pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, i) : raw.sqlite3_column_blob(stmt, i)); }
        }
        writer.WriteEndObject();
        writer.Flush();
        return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
    }
}
