using System.Buffers;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int AggregateBatchFlushBytes = 65536;

    private readonly record struct AggregateColumn(string Output, string Sql, bool IsBool);

    private readonly record struct PendingAggregateCell(int RowIndex, string Output);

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
            CompiledSchemaCatalog catalog => ExecuteAggregate(scope, collectionName, request, catalog.Schemas, cancellationToken),
        };
    }

    private static ValueTask<AggregateDocumentsOutcome> ExecuteAggregateAsync(
        ReadScope scope,
        string collectionName,
        AggregateRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(ExecuteAggregate(scope, collectionName, request, schemas, cancellationToken));

    private static AggregateDocumentsOutcome ExecuteAggregate(
        ReadScope scope,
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
            CompiledWhere compiled => RunAggregateSql(scope, schema, compiled, columns, groupParts, cancellationToken),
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
        ReadScope scope,
        CollectionDefinition schema,
        CompiledWhere compiled,
        List<AggregateColumn> columns,
        List<string> groupParts,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var groupSql = groupParts.Count > 0 ? $" GROUP BY {string.Join(", ", groupParts)}" : string.Empty;
        var orderSql = groupParts.Count > 0 ? $" ORDER BY {string.Join(", ", groupParts)}" : string.Empty;
        var selectSql = string.Join(", ", columns.Select(static c => c.Sql));
        var sql = $"SELECT {selectSql} FROM {table} t0 WHERE {compiled.Sql}{groupSql}{orderSql} LIMIT {QueryLimits.MaxAggregateRows + 1};";

        var db = SqliteRaw.GetHandle(scope.Conn);
        if (SqliteRaw.RentStatement(db, sql, out var lease) is { } prepErr)
        {
            return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var count = columns.Count;
        var rows = new List<Dictionary<string, JsonElement>>();
        var pending = new List<PendingAggregateCell>();
        ArrayBufferWriter<byte>? buffer = null;
        Utf8JsonWriter? writer = null;
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, compiled.Parameters);
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                if (rows.Count >= QueryLimits.MaxAggregateRows)
                {
                    healthy = true;
                    return new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields.");
                }

                var rowIndex = rows.Count;
                var row = new Dictionary<string, JsonElement>(count, StringComparer.Ordinal);
                for (var i = 0; i < count; i++)
                {
                    var col = columns[i];
                    var colType = raw.sqlite3_column_type(stmt, i);
                    if (colType == raw.SQLITE_NULL)
                    {
                        row[col.Output] = EngineJson.NullElement;
                        continue;
                    }

                    if (colType == raw.SQLITE_INTEGER)
                    {
                        var intVal = raw.sqlite3_column_int64(stmt, i);
                        if (col.IsBool)
                        {
                            row[col.Output] = intVal != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
                            continue;
                        }

                        if (writer is null)
                        {
                            buffer = EngineJson.AcquireBuffer();
                            writer = new Utf8JsonWriter(buffer, EngineJson.FastWriterOptions);
                            writer.WriteStartArray();
                        }

                        pending.Add(new PendingAggregateCell(rowIndex, col.Output));
                        writer.WriteNumberValue(intVal);
                        continue;
                    }

                    if (writer is null)
                    {
                        buffer = EngineJson.AcquireBuffer();
                        writer = new Utf8JsonWriter(buffer, EngineJson.FastWriterOptions);
                        writer.WriteStartArray();
                    }

                    pending.Add(new PendingAggregateCell(rowIndex, col.Output));
                    if (colType == raw.SQLITE_FLOAT)
                    {
                        writer.WriteNumberValue(raw.sqlite3_column_double(stmt, i));
                    }
                    else if (colType == raw.SQLITE_TEXT)
                    {
                        writer.WriteStringValue(raw.sqlite3_column_blob(stmt, i));
                    }
                    else
                    {
                        writer.WriteStringValue(raw.sqlite3_column_text(stmt, i).utf8_to_string());
                    }
                }

                rows.Add(row);

                if (writer is not null && buffer is not null && buffer.WrittenCount >= AggregateBatchFlushBytes)
                {
                    FlushPendingAggregateCells(writer, buffer, rows, pending, reopen: true);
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

            if (writer is not null && buffer is not null && pending.Count > 0)
            {
                FlushPendingAggregateCells(writer, buffer, rows, pending, reopen: false);
            }

            healthy = true;
            return new AggregateResponse(rows);
        }
        finally
        {
            writer?.Dispose();
            if (buffer is not null)
            {
                EngineJson.ReleaseBuffer(buffer);
            }
            lease.Return(healthy);
        }
    }

    private static void FlushPendingAggregateCells(
        Utf8JsonWriter writer,
        ArrayBufferWriter<byte> buffer,
        List<Dictionary<string, JsonElement>> rowMaps,
        List<PendingAggregateCell> pending,
        bool reopen)
    {
        writer.WriteEndArray();
        writer.Flush();

        var root = EngineJson.ParseStandalone(buffer.WrittenSpan);
        var idx = 0;
        foreach (var element in root.EnumerateArray())
        {
            var cell = pending[idx++];
            rowMaps[cell.RowIndex][cell.Output] = EngineJson.NormalizeDetached(element);
        }

        pending.Clear();
        buffer.ResetWrittenCount();
        if (reopen)
        {
            writer.Reset(buffer);
            writer.WriteStartArray();
        }
    }
}
