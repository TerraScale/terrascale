using System.Buffers;
using System.Text.Json;
using Microsoft.Data.Sqlite;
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
            CompiledSchemaCatalog catalog => await ExecuteAggregateAsync(scope, collectionName, request, catalog.Schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<AggregateDocumentsOutcome> ExecuteAggregateAsync(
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
            CompiledWhere compiled => await RunAggregateSqlAsync(scope, schema, compiled, columns, groupParts, cancellationToken).ConfigureAwait(false),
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

    private static async ValueTask<AggregateDocumentsOutcome> RunAggregateSqlAsync(
        ReadScope scope,
        CollectionDefinition schema,
        CompiledWhere compiled,
        List<AggregateColumn> columns,
        List<string> groupParts,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var groupSql = groupParts.Count > 0 ? $" GROUP BY {string.Join(", ", groupParts)}" : string.Empty;
        var orderSql = groupParts.Count > 0 ? $" ORDER BY {string.Join(", ", groupParts)}" : string.Empty;
        var selectSql = string.Join(", ", columns.Select(static c => c.Sql));
        var sql = $"SELECT {selectSql} FROM {table} t0 WHERE {compiled.Sql}{groupSql}{orderSql} LIMIT {QueryLimits.MaxAggregateRows + 1};";

        var rowsOutcome = await SqliteAdapter.QueryAsync<IReadOnlyDictionary<string, JsonElement>>(
            scope.Conn,
            scope.Tx,
            sql,
            compiled.Parameters,
            reader => ReadAggregateRow(columns, reader),
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows when rows.Count > QueryLimits.MaxAggregateRows =>
                new EngineValidationFailure($"Aggregate produces more than {QueryLimits.MaxAggregateRows} rows; narrow the filter or group by fewer fields."),
            IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows => new AggregateResponse(rows),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static Dictionary<string, JsonElement> ReadAggregateRow(
        List<AggregateColumn> columns,
        SqliteDataReader reader)
    {
        var count = columns.Count;
        var row = new Dictionary<string, JsonElement>(count, StringComparer.Ordinal);
        ArrayBufferWriter<byte>? buffer = null;
        Utf8JsonWriter? writer = null;
        int[]? pendingCols = null;
        var pendingCount = 0;

        try
        {
            for (var i = 0; i < count; i++)
            {
                if (reader.IsDBNull(i))
                {
                    row[columns[i].Output] = EngineJson.NullElement;
                    continue;
                }

                var val = reader.GetValue(i);
                if (columns[i].IsBool && val is long flag)
                {
                    row[columns[i].Output] = flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement;
                    continue;
                }

                if (val is bool b)
                {
                    row[columns[i].Output] = b ? EngineJson.TrueElement : EngineJson.FalseElement;
                    continue;
                }

                if (writer is null)
                {
                    buffer = EngineJson.AcquireBuffer();
                    writer = new Utf8JsonWriter(buffer);
                    writer.WriteStartArray();
                    pendingCols = ArrayPool<int>.Shared.Rent(count - i);
                }

                pendingCols![pendingCount++] = i;
                switch (val)
                {
                    case long l:
                        writer.WriteNumberValue(l);
                        break;
                    case double d:
                        writer.WriteNumberValue(d);
                        break;
                    case string s:
                        writer.WriteStringValue(s);
                        break;
                    case int iv:
                        writer.WriteNumberValue(iv);
                        break;
                    default:
                        writer.WriteStringValue(val.ToString() ?? string.Empty);
                        break;
                }
            }

            if (writer is not null && buffer is not null && pendingCols is not null)
            {
                writer.WriteEndArray();
                writer.Dispose();
                writer = null;

                using var doc = JsonDocument.Parse(buffer.WrittenMemory);
                var idx = 0;
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    row[columns[pendingCols[idx++]].Output] = element.Clone();
                }
            }
        }
        finally
        {
            writer?.Dispose();
            if (pendingCols is not null)
            {
                ArrayPool<int>.Shared.Return(pendingCols);
            }
            if (buffer is not null)
            {
                EngineJson.ReleaseBuffer(buffer);
            }
        }

        return row;
    }
}
