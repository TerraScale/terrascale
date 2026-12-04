using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct QueryCompileError(string Message);

public static class QueryLimits
{
    public const int MaxInValues = 500;
    public const int MaxParameters = 1000;
}

public readonly record struct CompiledWhere(
    string Sql,
    IReadOnlyList<(string Name, object? Value)> Parameters);

public readonly union CompileWhereOutcome(CompiledWhere, QueryCompileError);

public readonly record struct ResolvedRelation(
    string Name,
    string TargetCollection,
    string LocalField,
    string TargetField,
    bool Many);

public readonly union ResolveRelationOutcome(ResolvedRelation, QueryCompileError);

public readonly record struct CompiledOrderBy(string Sql);

public readonly union BuildOrderByOutcome(CompiledOrderBy, QueryCompileError);

internal static class QueryCompiler
{
    public static ResolveRelationOutcome ResolveRelation(
        CollectionDefinition source,
        string relationName,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections)
    {
        for (var i = 0; i < source.Relations.Count; i++)
        {
            var rel = source.Relations[i];
            if (rel.Name == relationName)
            {
                if (!allCollections.ContainsKey(rel.TargetCollection))
                {
                    return new QueryCompileError($"Relation '{relationName}' target collection '{rel.TargetCollection}' does not exist.");
                }
                return new ResolvedRelation(rel.Name, rel.TargetCollection, rel.LocalField, rel.TargetField, rel.Many);
            }
        }

        for (var i = 0; i < source.Fields.Count; i++)
        {
            var field = source.Fields[i];
            if (field.Type == FieldType.Ref && field.RefCollection is { } target)
            {
                var inferredName = field.Name.EndsWith("Id", StringComparison.Ordinal) && field.Name.Length > 2
                    ? field.Name[..^2]
                    : field.Name.EndsWith("_id", StringComparison.Ordinal) && field.Name.Length > 3
                        ? field.Name[..^3]
                        : field.Name;
                if (field.Name == relationName || inferredName == relationName)
                {
                    if (!allCollections.ContainsKey(target))
                    {
                        return new QueryCompileError($"Ref target collection '{target}' does not exist.");
                    }
                    return new ResolvedRelation(relationName, target, field.Name, "id", Many: false);
                }
            }
        }

        foreach (var candidate in allCollections.Values)
        {
            if (candidate.Name == relationName)
            {
                for (var i = 0; i < candidate.Fields.Count; i++)
                {
                    var field = candidate.Fields[i];
                    if (field.Type == FieldType.Ref && field.RefCollection == source.Name)
                    {
                        return new ResolvedRelation(relationName, candidate.Name, "id", field.Name, Many: true);
                    }
                }
            }
        }

        return new QueryCompileError($"Relation '{relationName}' is not defined on collection '{source.Name}'.");
    }

    public static CompileWhereOutcome CompileWhere(
        CollectionDefinition schema,
        FilterNode? filter,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias = "t0")
    {
        var parameters = new List<(string Name, object? Value)>();
        var counter = new Counter();
        if (filter is null)
        {
            return new CompiledWhere("1 = 1", parameters);
        }

        var sqlOutcome = CompileNode(schema, filter, allCollections, alias, parameters, counter, depth: 0);
        return sqlOutcome switch
        {
            CompiledSql when parameters.Count > QueryLimits.MaxParameters =>
                new QueryCompileError($"Filter compiles to {parameters.Count} parameters; the maximum is {QueryLimits.MaxParameters}."),
            CompiledSql sql => new CompiledWhere(sql.Sql, parameters),
            QueryCompileError err => err,
        };
    }

    public static BuildOrderByOutcome BuildOrderBy(CollectionDefinition schema, IReadOnlyList<SortSpec>? sorts, string alias)
    {
        if (sorts is null || sorts.Count == 0)
        {
            return new CompiledOrderBy($"{alias}.id ASC");
        }

        var parts = new string[sorts.Count];
        for (var i = 0; i < sorts.Count; i++)
        {
            var sort = sorts[i];
            var dir = sort.Direction switch
            {
                SortDirection.Asc => "ASC",
                SortDirection.Desc => "DESC",
                _ => throw new UnreachableException(),
            };
            var resolved = SchemaCompiler.ResolveFieldExpression(schema, sort.Field, alias);
            var error = resolved switch
            {
                FieldExpression expr => AssignPart(parts, i, $"{expr.Sql} {dir}"),
                FieldPathError err => new QueryCompileError($"Sort {err.Message}"),
            };
            if (error is { } failed)
            {
                return failed;
            }
        }
        return new CompiledOrderBy(string.Join(", ", parts));
    }

    private readonly record struct CompiledSql(string Sql);

    private readonly union CompileFragmentOutcome(CompiledSql, QueryCompileError);

    private static CompileFragmentOutcome CompileNode(
        CollectionDefinition schema,
        FilterNode node,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        if (depth > 16)
        {
            return new QueryCompileError("Filter nesting depth exceeds limit of 16.");
        }

        if (node.Op is FilterOperator.And or FilterOperator.Or)
        {
            if (node.Children is null || node.Children.Count == 0)
            {
                return new CompiledSql(node.Op == FilterOperator.And ? "1 = 1" : "1 = 0");
            }
            var joiner = node.Op == FilterOperator.And ? " AND " : " OR ";
            var parts = new List<string>(node.Children.Count);
            for (var i = 0; i < node.Children.Count; i++)
            {
                var childOutcome = CompileNode(schema, node.Children[i], allCollections, alias, parameters, counter, depth + 1);
                var error = childOutcome switch
                {
                    CompiledSql sql => AddFragment(parts, sql.Sql),
                    QueryCompileError err => (QueryCompileError?)err,
                };
                if (error is { } failed)
                {
                    return failed;
                }
            }
            return new CompiledSql(string.Join(joiner, parts));
        }

        if (node.Op == FilterOperator.Not)
        {
            if (node.Children is null || node.Children.Count != 1)
            {
                return new QueryCompileError("Not operator requires exactly one child filter.");
            }
            var inner = CompileNode(schema, node.Children[0], allCollections, alias, parameters, counter, depth + 1);
            return inner switch
            {
                CompiledSql sql => new CompiledSql($"NOT ({sql.Sql})"),
                QueryCompileError err => err,
            };
        }

        if (node.Op == FilterOperator.Relation)
        {
            if (string.IsNullOrWhiteSpace(node.RelationName))
            {
                return new QueryCompileError("Relation filter requires relationName.");
            }
            var relOutcome = ResolveRelation(schema, node.RelationName, allCollections);
            return relOutcome switch
            {
                QueryCompileError relErr => relErr,
                ResolvedRelation rel => CompileRelationExists(schema, rel, node.RelationFilter, allCollections, alias, parameters, counter, depth),
            };
        }

        if (node.Field is not { } fieldPath)
        {
            return new QueryCompileError($"Operator '{node.Op}' requires a field.");
        }

        var resolved = SchemaCompiler.ResolveFieldExpression(schema, fieldPath, alias);
        return resolved switch
        {
            FieldExpression field => CompileLeaf(node, field.Sql, parameters, counter),
            FieldPathError err => new QueryCompileError($"Filter {err.Message}"),
        };
    }

    private static CompileFragmentOutcome CompileLeaf(
        FilterNode node,
        string expr,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        if (node.Op == FilterOperator.IsNull)
        {
            var expectNull = node.Value is not { ValueKind: JsonValueKind.False };
            return new CompiledSql(expectNull ? $"{expr} IS NULL" : $"{expr} IS NOT NULL");
        }

        if (node.Op == FilterOperator.In)
        {
            if (node.Value is not { ValueKind: JsonValueKind.Array } arr)
            {
                return new QueryCompileError("In operator requires an array value.");
            }
            var count = arr.GetArrayLength();
            if (count == 0)
            {
                return new CompiledSql("1 = 0");
            }
            if (count > QueryLimits.MaxInValues)
            {
                return new QueryCompileError($"In operator accepts at most {QueryLimits.MaxInValues} values; got {count}.");
            }
            if (parameters.Count + count > QueryLimits.MaxParameters)
            {
                return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxParameters} parameters.");
            }
            var placeholders = new string[count];
            var idx = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (!IsFiniteOrNonNumeric(item))
                {
                    return new QueryCompileError("Numeric filter values must be finite.");
                }
                var pName = counter.NextParam();
                parameters.Add((pName, ToSqliteScalar(item)));
                placeholders[idx++] = pName;
            }
            return new CompiledSql($"{expr} IN ({string.Join(", ", placeholders)})");
        }

        if (node.Value is not { } val)
        {
            return new QueryCompileError($"Operator '{node.Op}' requires a value.");
        }

        if (node.Op is FilterOperator.Contains or FilterOperator.StartsWith or FilterOperator.EndsWith)
        {
            if (val.ValueKind != JsonValueKind.String || val.GetString() is not { } text)
            {
                return new QueryCompileError($"Operator '{node.Op}' requires a string value.");
            }
            var escaped = EscapeLike(text);
            var pattern = node.Op switch
            {
                FilterOperator.Contains => $"%{escaped}%",
                FilterOperator.StartsWith => $"{escaped}%",
                FilterOperator.EndsWith => $"%{escaped}",
                _ => throw new UnreachableException(),
            };
            var pName = counter.NextParam();
            parameters.Add((pName, pattern));
            return new CompiledSql($"{expr} LIKE {pName} ESCAPE '\\'");
        }

        if (!IsFiniteOrNonNumeric(val))
        {
            return new QueryCompileError("Numeric filter values must be finite.");
        }

        var scalar = ToSqliteScalar(val);
        if (scalar is null)
        {
            return node.Op switch
            {
                FilterOperator.Eq => new CompiledSql($"{expr} IS NULL"),
                FilterOperator.Neq => new CompiledSql($"{expr} IS NOT NULL"),
                _ => new QueryCompileError($"Operator '{node.Op}' cannot compare null."),
            };
        }

        var param = counter.NextParam();
        parameters.Add((param, scalar));
        return node.Op switch
        {
            FilterOperator.Eq => new CompiledSql($"{expr} = {param}"),
            FilterOperator.Neq => new CompiledSql($"{expr} != {param}"),
            FilterOperator.Gt => new CompiledSql($"{expr} > {param}"),
            FilterOperator.Gte => new CompiledSql($"{expr} >= {param}"),
            FilterOperator.Lt => new CompiledSql($"{expr} < {param}"),
            FilterOperator.Lte => new CompiledSql($"{expr} <= {param}"),
            _ => throw new UnreachableException(),
        };
    }

    private static CompileFragmentOutcome CompileRelationExists(
        CollectionDefinition schema,
        ResolvedRelation rel,
        FilterNode? relationFilter,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        var targetSchema = allCollections[rel.TargetCollection];
        var subAlias = $"t{counter.NextAlias()}";
        var localResolved = SchemaCompiler.ResolveFieldExpression(schema, rel.LocalField, alias);
        var targetResolved = SchemaCompiler.ResolveFieldExpression(targetSchema, rel.TargetField, subAlias);
        return localResolved switch
        {
            FieldPathError localErr => new QueryCompileError($"Relation '{rel.Name}' localField: {localErr.Message}"),
            FieldExpression localExpr => targetResolved switch
            {
                FieldPathError targetErr => new QueryCompileError($"Relation '{rel.Name}' targetField: {targetErr.Message}"),
                FieldExpression targetExpr => CompileRelationExistsJoin(
                    targetSchema, subAlias, $"{targetExpr.Sql} = {localExpr.Sql}", relationFilter, allCollections, parameters, counter, depth),
            },
        };
    }

    private static CompileFragmentOutcome CompileRelationExistsJoin(
        CollectionDefinition targetSchema,
        string subAlias,
        string joinCondition,
        FilterNode? relationFilter,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        var targetTable = Identifiers.Quote(Identifiers.CollectionTable(targetSchema.Name));
        if (relationFilter is null)
        {
            return new CompiledSql($"EXISTS (SELECT 1 FROM {targetTable} {subAlias} WHERE {joinCondition})");
        }
        var subOutcome = CompileNode(targetSchema, relationFilter, allCollections, subAlias, parameters, counter, depth + 1);
        return subOutcome switch
        {
            CompiledSql subSql => new CompiledSql($"EXISTS (SELECT 1 FROM {targetTable} {subAlias} WHERE {joinCondition} AND ({subSql.Sql}))"),
            QueryCompileError err => err,
        };
    }

    public static bool IsFiniteOrNonNumeric(JsonElement element) =>
        element.ValueKind != JsonValueKind.Number
        || element.TryGetInt64(out _)
        || element.TryGetDouble(out var real) && double.IsFinite(real);

    public static object? ToSqliteScalar(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.Number when element.TryGetInt64(out var l) => l,
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.Object or JsonValueKind.Array => element.GetRawText(),
        _ => throw new UnreachableException(),
    };

    private static string EscapeLike(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is '\\' or '%' or '_')
            {
                sb.Append('\\');
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static QueryCompileError? AddFragment(List<string> parts, string sql)
    {
        parts.Add($"({sql})");
        return null;
    }

    private static QueryCompileError? AssignPart(string[] parts, int index, string sql)
    {
        parts[index] = sql;
        return null;
    }

    private sealed class Counter
    {
        private int _param;
        private int _alias;

        public string NextParam() => $"@p{++_param}";

        public int NextAlias() => ++_alias;
    }

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.UnixEpoch;
}
