using System.Diagnostics;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private sealed record AggregatePaging(int Limit, IReadOnlyList<SortKey> Keys, int[] KeyOrdinals);

    private static bool UsesAggregatePaging(AggregateRequest request) =>
        request.Having is not null || request.Sort is { Count: > 0 } || request.Limit is not null || request.Cursor is not null;

    private static EngineValidationFailure? AddGroupExpression(
        CollectionDefinition schema, Dictionary<string, CollectionDefinition> schemas, string name, ExprNode expr, int index,
        List<(string Name, object? Value)> parameters, List<AggregateColumn> columns, List<string> groupParts, List<FieldType?> types, CompiledCollection? compiledCollection = null)
    {
        var compiled = QueryCompiler.CompileValue(schema, schemas, expr, "t0", $"@_g{index}_", $"groupBy[{name}].expr", compiledCollection: compiledCollection);
        if (compiled is not CompiledValueExpr value)
        {
            return compiled switch
            {
                QueryCompileError err => new EngineValidationFailure(err.Message),
                CompiledValueExpr => new EngineValidationFailure($"GroupBy '{name}' could not be compiled."),
            };
        }
        parameters.AddRange(value.Parameters);
        columns.Add(new AggregateColumn(name, value.Sql, value.Type == FieldType.Bool, IsMetric: false));
        groupParts.Add(value.Sql);
        types.Add(value.Type);
        return null;
    }

    private static EngineValidationFailure? AddExpressionMetric(
        CollectionDefinition schema, Dictionary<string, CollectionDefinition> schemas, AggregateMetric metric, ExprNode expr, int index,
        HashSet<string> seenOutputs, List<(string Name, object? Value)> parameters, List<AggregateColumn> columns, List<FieldType?> types, CompiledCollection? compiledCollection = null)
    {
        if (string.IsNullOrWhiteSpace(metric.As) || !Identifiers.IsValidName(metric.As)) { return new EngineValidationFailure($"Metric {index} requires a valid alias."); }
        if (!Enum.IsDefined(metric.Function)) { return new EngineValidationFailure($"Metric '{metric.As}' has an unsupported function."); }
        if (!seenOutputs.Add(metric.As)) { return new EngineValidationFailure($"Metric alias '{metric.As}' collides with another output column."); }
        if (!string.IsNullOrEmpty(metric.Field)) { return new EngineValidationFailure($"Metric '{metric.As}' takes 'field' or 'expr', not both."); }

        var compiled = QueryCompiler.CompileValue(schema, schemas, expr, "t0", $"@_m{index}_", $"metrics[{metric.As}].expr", compiledCollection: compiledCollection);
        if (compiled is not CompiledValueExpr value)
        {
            return compiled switch
            {
                QueryCompileError err => new EngineValidationFailure(err.Message),
                CompiledValueExpr => new EngineValidationFailure($"Metric '{metric.As}' could not be compiled."),
            };
        }
        var numeric = value.Type is FieldType.Whole or FieldType.Real or null;
        if (metric.Function is AggregateFunction.Sum or AggregateFunction.Avg && !numeric)
        {
            return new EngineValidationFailure($"Metric '{metric.As}': {metric.Function} needs a number; the expression gives {value.Type}.");
        }
        if (metric.Function is AggregateFunction.Min or AggregateFunction.Max && value.Type == FieldType.Bool)
        {
            return new EngineValidationFailure($"Metric '{metric.As}': {metric.Function} cannot order Bool values.");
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
        parameters.AddRange(value.Parameters);
        columns.Add(new AggregateColumn(metric.As, $"{function}({value.Sql})", IsBool: false, IsMetric: true));
        types.Add(metric.Function switch
        {
            AggregateFunction.Count => FieldType.Whole,
            AggregateFunction.Avg => FieldType.Real,
            AggregateFunction.Sum or AggregateFunction.Min or AggregateFunction.Max => value.Type,
            _ => throw new UnreachableException(),
        });
        return null;
    }

    private static FieldType? MetricOutputType(CollectionDefinition schema, AggregateMetric metric) => metric.Function switch
    {
        AggregateFunction.Count => FieldType.Whole,
        AggregateFunction.Avg => FieldType.Real,
        AggregateFunction.Sum or AggregateFunction.Min or AggregateFunction.Max =>
            string.IsNullOrEmpty(metric.Field) ? null : QueryCompiler.DeclaredType(schema, metric.Field) is FieldType.Bool ? FieldType.Whole : QueryCompiler.DeclaredType(schema, metric.Field),
        _ => throw new UnreachableException(),
    };

    private static object?[] ReadKeyValues(sqlite3_stmt stmt, nint pStmt, int[] ordinals)
    {
        var values = new object?[ordinals.Length];
        for (var i = 0; i < ordinals.Length; i++)
        {
            var column = ordinals[i];
            var type = pStmt != 0 ? NativeSqlite.ColumnType(pStmt, column) : raw.sqlite3_column_type(stmt, column);
            values[i] = type switch
            {
                raw.SQLITE_INTEGER => pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, column) : raw.sqlite3_column_int64(stmt, column),
                raw.SQLITE_FLOAT => pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, column) : raw.sqlite3_column_double(stmt, column),
                raw.SQLITE_NULL => null,
                _ => raw.sqlite3_column_text(stmt, column).utf8_to_string(),
            };
        }
        return values;
    }

    private static string? SystemColumn(string output) => output switch
    {
        "id" => "id",
        "createdAt" => "_created_at",
        "updatedAt" => "_updated_at",
        _ => null,
    };

    private static string? UnknownSystemOutput(FilterNode? node, Dictionary<string, int> outputs) =>
        node is null
            ? null
            : UnknownSystemOutput(node.Field, outputs)
                ?? node.Fields?.Select(field => UnknownSystemOutput(field, outputs)).FirstOrDefault(static name => name is not null)
                ?? node.Children?.Select(child => UnknownSystemOutput(child, outputs)).FirstOrDefault(static name => name is not null)
                ?? node.Args?.Select(arg => UnknownSystemOutput(arg, outputs)).FirstOrDefault(static name => name is not null);

    private static string? UnknownSystemOutput(ExprNode node, Dictionary<string, int> outputs) =>
        UnknownSystemOutput(node.Field, outputs)
            ?? UnknownSystemOutput(node.Predicate, outputs)
            ?? node.Args?.Select(arg => UnknownSystemOutput(arg, outputs)).FirstOrDefault(static name => name is not null);

    private static string? UnknownSystemOutput(string? field, Dictionary<string, int> outputs) =>
        field is not null && SystemColumn(field) is not null && !outputs.ContainsKey(field) ? field : null;

    private static EngineValidationFailure? BuildPagedAggregateSql(
        CollectionDefinition schema, AggregateRequest request, List<AggregateColumn> columns, List<FieldType?> types, int groupCount,
        string innerFrom, ref CompiledWhere compiledWhere, out string sql, out AggregatePaging? paging)
    {
        sql = string.Empty;
        paging = null;
        var limit = request.Limit ?? QueryLimits.MaxAggregateRows;
        if (limit is < 1 or > QueryLimits.MaxAggregateRows) { return new EngineValidationFailure($"Aggregate limit must be between 1 and {QueryLimits.MaxAggregateRows}."); }

        var aliases = new string[columns.Count];
        var fields = new List<FieldDefinition>(columns.Count);
        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var select = new string[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var output = columns[i].Output;
            var named = Identifiers.IsValidName(output);
            aliases[i] = SystemColumn(output) ?? (named ? Identifiers.Quote(Identifiers.FieldColumn(output)) : $"\"_o{i}\"");
            select[i] = $"{columns[i].Sql} AS {aliases[i]}";
            ordinals[output] = i;
            if (named)
            {
                fields.Add(new FieldDefinition(output, types[i] ?? (columns[i].IsMetric ? FieldType.Real : FieldType.Text)));
            }
        }
        var outputs = new CollectionDefinition(schema.Name, CollectionMode.Schema, fields, [], []);

        var parameters = new List<(string Name, object? Value)>(compiledWhere.Parameters);
        var outerWhere = "1 = 1";
        if (request.Having is { } having)
        {
            if (UnknownSystemOutput(having, ordinals) is { } unknown)
            {
                return new EngineValidationFailure($"Having refers to the output names (groups and metrics): '{unknown}' is not one of them.");
            }
            var compiledHaving = QueryCompiler.CompileWhere(outputs, having, new Dictionary<string, CollectionDefinition>(StringComparer.Ordinal), string.Empty, parameterPrefix: "@_h");
            if (compiledHaving is not CompiledWhere havingWhere)
            {
                return compiledHaving switch
                {
                    QueryCompileError err => new EngineValidationFailure($"Having refers to the output names (groups and metrics): {err.Message}"),
                    CompiledWhere => new EngineValidationFailure("Having could not be compiled."),
                };
            }
            outerWhere = havingWhere.Sql;
            parameters.AddRange(havingWhere.Parameters);
        }

        var keys = new List<SortKey>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var keyOrdinals = new List<int>();
        var sorts = request.Sort ?? [];
        if (sorts.Count > QueryLimits.MaxSortEntries) { return new EngineValidationFailure($"Sort accepts at most {QueryLimits.MaxSortEntries} entries."); }
        for (var i = 0; i < sorts.Count; i++)
        {
            if (sorts[i] is not { Expr: null } sort || !ordinals.TryGetValue(sort.Field, out var ordinal))
            {
                return new EngineValidationFailure($"Aggregate sort entry {i} must name an output (a group or a metric).");
            }
            if (!used.Add(sort.Field)) { return new EngineValidationFailure($"Aggregate sort names '{sort.Field}' twice."); }
            keys.Add(new SortKey(sort.Field, aliases[ordinal], sort.Direction == SortDirection.Desc));
            keyOrdinals.Add(ordinal);
        }
        for (var i = 0; i < groupCount; i++)
        {
            if (used.Add(columns[i].Output))
            {
                keys.Add(new SortKey(columns[i].Output, aliases[i], Descending: false));
                keyOrdinals.Add(i);
            }
        }

        if (request.Cursor is { } cursor)
        {
            if (groupCount == 0) { return new EngineValidationFailure("An aggregate without groupBy has one row; it takes no cursor."); }
            var decoded = QueryCompiler.DecodeCursor(cursor, keys);
            if (decoded is not CursorPredicate predicate)
            {
                return decoded switch
                {
                    QueryCompileError err => new EngineValidationFailure(err.Message),
                    CursorPredicate => new EngineValidationFailure("Cursor is invalid."),
                };
            }
            outerWhere = $"({outerWhere}) AND {predicate.Sql}";
            parameters.AddRange(predicate.Parameters);
        }

        var order = keys.Count > 0 ? $" ORDER BY {QueryCompiler.OrderBySql(keys)}" : string.Empty;
        sql = $"SELECT * FROM (SELECT {string.Join(", ", select)} {innerFrom}) WHERE {outerWhere}{order} LIMIT {limit + 1};";
        compiledWhere = new CompiledWhere(compiledWhere.Sql, parameters);
        paging = new AggregatePaging(limit, keys, [.. keyOrdinals]);
        return null;
    }
}
