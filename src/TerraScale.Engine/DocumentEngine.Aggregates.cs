using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static async ValueTask<AggregateDocumentsOutcome> RunAggregateAsync(
        SqliteConnection conn,
        string collectionName,
        AggregateRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await ExecuteAggregateAsync(conn, collectionName, request, schemas, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<AggregateDocumentsOutcome> ExecuteAggregateAsync(
        SqliteConnection conn,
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

        var selectParts = new List<string>(groupBy.Count + metrics.Count);
        var groupParts = new List<string>(groupBy.Count);
        var outputNames = new List<string>(groupBy.Count + metrics.Count);
        var seenOutputs = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < groupBy.Count; i++)
        {
            var field = groupBy[i];
            if (!seenOutputs.Add(field))
            {
                return new EngineValidationFailure($"GroupBy field '{field}' is duplicated.");
            }
            var resolved = SchemaCompiler.ResolveFieldExpression(schema, field, "t0");
            var groupError = resolved switch
            {
                FieldExpression expr => AddGroupColumn(selectParts, groupParts, outputNames, field, expr.Sql),
                FieldPathError err => new EngineValidationFailure($"GroupBy {err.Message}"),
            };
            if (groupError is { } failedGroup)
            {
                return failedGroup;
            }
        }

        for (var i = 0; i < metrics.Count; i++)
        {
            var metric = metrics[i];
            if (!Identifiers.IsValidName(metric.As))
            {
                return new EngineValidationFailure($"Metric alias '{metric.As}' is invalid.");
            }
            if (!seenOutputs.Add(metric.As))
            {
                return new EngineValidationFailure($"Metric alias '{metric.As}' collides with another output column.");
            }
            if (metric.Function == AggregateFunction.Count && string.IsNullOrEmpty(metric.Field))
            {
                selectParts.Add("COUNT(*)");
                outputNames.Add(metric.As);
                continue;
            }
            if (metric.Field is not { } fPath)
            {
                return new EngineValidationFailure($"Metric '{metric.As}' requires a field.");
            }
            var function = metric.Function switch
            {
                AggregateFunction.Count => "COUNT",
                AggregateFunction.Sum => "SUM",
                AggregateFunction.Avg => "AVG",
                AggregateFunction.Min => "MIN",
                AggregateFunction.Max => "MAX",
                _ => throw new UnreachableException(),
            };
            var resolved = SchemaCompiler.ResolveFieldExpression(schema, fPath, "t0");
            var metricError = resolved switch
            {
                FieldExpression expr => AddMetricColumn(selectParts, outputNames, metric.As, $"{function}({expr.Sql})"),
                FieldPathError err => new EngineValidationFailure($"Metric '{metric.As}': {err.Message}"),
            };
            if (metricError is { } failedMetric)
            {
                return failedMetric;
            }
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        return whereOutcome switch
        {
            QueryCompileError err => new EngineValidationFailure(err.Message),
            CompiledWhere compiled => await RunAggregateSqlAsync(conn, schema, compiled, selectParts, groupParts, outputNames, cancellationToken).ConfigureAwait(false),
        };
    }

    private static EngineValidationFailure? AddGroupColumn(
        List<string> selectParts,
        List<string> groupParts,
        List<string> outputNames,
        string field,
        string expression)
    {
        selectParts.Add(expression);
        groupParts.Add(expression);
        outputNames.Add(field);
        return null;
    }

    private static EngineValidationFailure? AddMetricColumn(
        List<string> selectParts,
        List<string> outputNames,
        string alias,
        string expression)
    {
        selectParts.Add(expression);
        outputNames.Add(alias);
        return null;
    }

    private static async ValueTask<AggregateDocumentsOutcome> RunAggregateSqlAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        CompiledWhere compiled,
        List<string> selectParts,
        List<string> groupParts,
        List<string> outputNames,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var groupSql = groupParts.Count > 0 ? $" GROUP BY {string.Join(", ", groupParts)}" : string.Empty;
        var sql = $"SELECT {string.Join(", ", selectParts)} FROM {table} t0 WHERE {compiled.Sql}{groupSql};";

        var rowsOutcome = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            sql,
            compiled.Parameters,
            reader =>
            {
                var row = new Dictionary<string, JsonElement>(outputNames.Count, StringComparer.Ordinal);
                for (var i = 0; i < outputNames.Count; i++)
                {
                    row[outputNames[i]] = reader.IsDBNull(i)
                        ? EngineJson.ToElement(null)
                        : EngineJson.ToElement(reader.GetValue(i));
                }
                return (IReadOnlyDictionary<string, JsonElement>)row;
            },
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows => new AggregateResponse(rows),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
