using System.Buffers;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct AggregateColumn(string Output, string Sql, bool IsBool);

    private async ValueTask<AggregateDocumentsOutcome> LoadAndAggregateAsync(
        string databaseKey,
        ReadScope scope,
        string collectionName,
        AggregateRequest request,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => ExecuteAggregateSync(scope, collectionName, request, catalog.Schemas, cancellationToken),
        };
    }

    private static AggregateDocumentsOutcome ExecuteAggregateSync(
        ReadScope scope,
        string collectionName,
        AggregateRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var db = SqliteRaw.GetHandle(scope.Conn);
        return ExecuteAggregateSync(db, SqliteAdapter.GetPooledHandleState(db), collectionName, request, schemas, cancellationToken);
    }

    private static AggregateDocumentsOutcome ExecuteAggregateSync(
        sqlite3 db,
        RawHandleState? state,
        string collectionName,
        AggregateRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var metrics = request.Metrics is { Count: > 0 } m
            ? m
            : [new AggregateMetric("count", AggregateFunction.Count)];
        var groupBy = request.GroupBy ?? [];
        if (groupBy.Count > QueryLimits.MaxGroupBy)
        {
            return new EngineValidationFailure($"GroupBy accepts at most {QueryLimits.MaxGroupBy} fields.");
        }
        if (metrics.Count > QueryLimits.MaxMetrics)
        {
            return new EngineValidationFailure($"Aggregate accepts at most {QueryLimits.MaxMetrics} metrics.");
        }

        var columns = new List<AggregateColumn>(groupBy.Count + metrics.Count);
        var groupParts = new List<string>(groupBy.Count);
        var seenOutputs = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < groupBy.Count; i++)
        {
            var field = groupBy[i];
            if (string.IsNullOrWhiteSpace(field))
            {
                return new EngineValidationFailure($"GroupBy entry {i} must name a field.");
            }
            if (!seenOutputs.Add(field))
            {
                return new EngineValidationFailure($"GroupBy field '{field}' is duplicated.");
            }
            var resolved = SchemaCompiler.ResolveFieldExpression(schema, field, "t0");
            switch (resolved)
            {
                case FieldExpression expr:
                    columns.Add(new AggregateColumn(field, expr.Sql, QueryCompiler.DeclaredType(schema, field) == FieldType.Bool));
                    groupParts.Add(expr.Sql);
                    break;
                case FieldPathError err:
                    return new EngineValidationFailure($"GroupBy {err.Message}");
            }
        }

        for (var i = 0; i < metrics.Count; i++)
        {
            var metricError = AddMetric(schema, metrics[i], i, seenOutputs, columns);
            if (metricError is { } failed)
            {
                return failed;
            }
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        return whereOutcome switch
        {
            QueryCompileError err => new EngineValidationFailure(err.Message),
            CompiledWhere compiled => RunAggregateSql(db, state, schema, compiled, columns, groupParts, cancellationToken),
        };
    }

    private static EngineValidationFailure? AddMetric(
        CollectionDefinition schema,
        AggregateMetric? metric,
        int index,
        HashSet<string> seenOutputs,
        List<AggregateColumn> columns)
    {
        if (metric is null || string.IsNullOrWhiteSpace(metric.As))
        {
            return new EngineValidationFailure($"Metric {index} requires an alias.");
        }
        if (!Identifiers.IsValidName(metric.As))
        {
            return new EngineValidationFailure($"Metric alias '{metric.As}' is invalid.");
        }
        if (!Enum.IsDefined(metric.Function))
        {
            return new EngineValidationFailure($"Metric '{metric.As}' has an unsupported function.");
        }
        if (!seenOutputs.Add(metric.As))
        {
            return new EngineValidationFailure($"Metric alias '{metric.As}' collides with another output column.");
        }
        if (metric.Function == AggregateFunction.Count && string.IsNullOrEmpty(metric.Field))
        {
            columns.Add(new AggregateColumn(metric.As, "COUNT(*)", IsBool: false));
            return null;
        }
        if (string.IsNullOrWhiteSpace(metric.Field))
        {
            return new EngineValidationFailure($"Metric '{metric.As}' requires a field.");
        }

        var function = metric.Function == AggregateFunction.Count ? "COUNT"
            : metric.Function == AggregateFunction.Sum ? "SUM"
            : metric.Function == AggregateFunction.Avg ? "AVG"
            : metric.Function == AggregateFunction.Min ? "MIN"
            : "MAX";
        var resolved = SchemaCompiler.ResolveFieldExpression(schema, metric.Field, "t0");
        switch (resolved)
        {
            case FieldExpression expr:
                columns.Add(new AggregateColumn(metric.As, $"{function}({expr.Sql})", IsBool: false));
                return null;
            case FieldPathError err:
                return new EngineValidationFailure($"Metric '{metric.As}': {err.Message}");
        }

        return null;
    }

    private static AggregateDocumentsOutcome RunAggregateSql(
        sqlite3 db,
        RawHandleState? state,
        CollectionDefinition schema,
        CompiledWhere compiled,
        List<AggregateColumn> columns,
        List<string> groupParts,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var groupSql = groupParts.Count == 1
            ? string.Concat(" GROUP BY ", groupParts[0])
            : groupParts.Count > 1 ? $" GROUP BY {string.Join(", ", groupParts)}" : string.Empty;
        var orderSql = groupParts.Count == 1
            ? string.Concat(" ORDER BY ", groupParts[0])
            : groupParts.Count > 1 ? $" ORDER BY {string.Join(", ", groupParts)}" : string.Empty;
        string selectSql;
        if (columns.Count == 1)
        {
            selectSql = columns[0].Sql;
        }
        else if (columns.Count == 2)
        {
            selectSql = string.Concat(columns[0].Sql, ", ", columns[1].Sql);
        }
        else
        {
            var sb = new StringBuilder();
            for (var i = 0; i < columns.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }
                sb.Append(columns[i].Sql);
            }
            selectSql = sb.ToString();
        }
        var sql = $"SELECT {selectSql} FROM {table} t0 WHERE {compiled.Sql}{groupSql}{orderSql} LIMIT {QueryLimits.MaxAggregateRows + 1};";

        var prepErr = SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: compiled.Parameters.Count == 0);
        if (prepErr is { } err)
        {
            return err is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(err));
        }

        var healthy = false;
        var wasReset = false;
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            if (compiled.Parameters.Count > 0)
            {
                SqliteRaw.BindNamedParameters(stmt, pStmt, compiled.Parameters);
            }

            var rows = new List<IReadOnlyDictionary<string, JsonElement>>(16);
            int rc;
            if (pStmt != 0)
            {
                while ((rc = NativeSqlite.Step(pStmt)) == raw.SQLITE_ROW)
                {
                    if (rows.Count >= QueryLimits.MaxAggregateRows)
                    {
                        wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                        healthy = true;
                        return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
                    }

                    rows.Add(ReadAggregateRowRaw(columns, pStmt, buffer, writer));
                }

                if (rc == raw.SQLITE_DONE)
                {
                    wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                }
            }
            else if (NativeSqlite.IsAvailable)
            {
                var added = false;
                try
                {
                    stmt.DangerousAddRef(ref added);
                    var localPtr = stmt.DangerousGetHandle();
                    while ((rc = NativeSqlite.Step(localPtr)) == raw.SQLITE_ROW)
                    {
                        if (rows.Count >= QueryLimits.MaxAggregateRows)
                        {
                            wasReset = NativeSqlite.Reset(localPtr) == raw.SQLITE_OK;
                            healthy = true;
                            return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
                        }

                        rows.Add(ReadAggregateRowRaw(columns, localPtr, buffer, writer));
                    }

                    if (rc == raw.SQLITE_DONE)
                    {
                        wasReset = NativeSqlite.Reset(localPtr) == raw.SQLITE_OK;
                    }
                }
                finally { if (added) { stmt.DangerousRelease(); } }
            }
            else
            {
                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    if (rows.Count >= QueryLimits.MaxAggregateRows)
                    {
                        healthy = true;
                        return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
                    }

                    rows.Add(ReadAggregateRowRaw(columns, stmt, buffer, writer));
                }
            }

            if (rc != raw.SQLITE_DONE)
            {
                if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var mapped = SqliteRaw.MapError(db, rc);
                return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
            }

            healthy = true;
            return new AggregateResponse(rows);
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    private static RawJsonDocumentData ReadAggregateRowRaw(
        List<AggregateColumn> columns,
        nint pStmt,
        ArrayBufferWriter<byte> buffer,
        Utf8JsonWriter writer)
    {
        buffer.ResetWrittenCount();
        writer.Reset(buffer);
        writer.WriteStartObject();
        var count = columns.Count;
        for (var i = 0; i < count; i++)
        {
            var col = columns[i];
            writer.WritePropertyName(col.Output);
            var colType = NativeSqlite.ColumnType(pStmt, i);
            if (colType == raw.SQLITE_NULL)
            {
                writer.WriteNullValue();
            }
            else if (colType == raw.SQLITE_INTEGER)
            {
                var v = NativeSqlite.ColumnInt64(pStmt, i);
                if (col.IsBool) { writer.WriteBooleanValue(v != 0); }
                else { writer.WriteNumberValue(v); }
            }
            else if (colType == raw.SQLITE_FLOAT)
            {
                writer.WriteNumberValue(NativeSqlite.ColumnDouble(pStmt, i));
            }
            else
            {
                writer.WriteStringValue(NativeSqlite.ColumnBlobSpan(pStmt, i));
            }
        }
        writer.WriteEndObject();
        writer.Flush();
        return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
    }

    private static RawJsonDocumentData ReadAggregateRowRaw(
        List<AggregateColumn> columns,
        sqlite3_stmt stmt,
        ArrayBufferWriter<byte> buffer,
        Utf8JsonWriter writer)
    {
        buffer.ResetWrittenCount();
        writer.Reset(buffer);
        writer.WriteStartObject();
        var count = columns.Count;
        for (var i = 0; i < count; i++)
        {
            var col = columns[i];
            writer.WritePropertyName(col.Output);
            var colType = raw.sqlite3_column_type(stmt, i);
            if (colType == raw.SQLITE_NULL)
            {
                writer.WriteNullValue();
            }
            else if (colType == raw.SQLITE_INTEGER)
            {
                var v = raw.sqlite3_column_int64(stmt, i);
                if (col.IsBool)
                {
                    writer.WriteBooleanValue(v != 0);
                }
                else
                {
                    writer.WriteNumberValue(v);
                }
            }
            else if (colType == raw.SQLITE_FLOAT)
            {
                writer.WriteNumberValue(raw.sqlite3_column_double(stmt, i));
            }
            else
            {
                writer.WriteStringValue(raw.sqlite3_column_blob(stmt, i));
            }
        }
        writer.WriteEndObject();
        writer.Flush();
        return new RawJsonDocumentData(buffer.WrittenSpan.ToArray());
    }
}
