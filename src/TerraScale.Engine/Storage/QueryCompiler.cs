using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct QueryCompileError(string Message);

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
            CompiledSql sql => new CompiledWhere(sql.Sql, parameters),
            QueryCompileError err => err,
        };
    }

    public static string? BuildOrderBy(CollectionDefinition schema, IReadOnlyList<SortSpec>? sorts, string alias, out string? error)
    {
        error = null;
        if (sorts is null || sorts.Count == 0)
        {
            return $"{alias}.id ASC";
        }

        var parts = new string[sorts.Count];
        for (var i = 0; i < sorts.Count; i++)
        {
            var sort = sorts[i];
            if (!Identifiers.IsValidFieldPath(sort.Field))
            {
                error = $"Sort field '{sort.Field}' is invalid.";
                return null;
            }
            var expr = SchemaCompiler.ResolveFieldExpression(schema, sort.Field, alias);
            var dir = sort.Direction switch
            {
                SortDirection.Asc => "ASC",
                SortDirection.Desc => "DESC",
                _ => throw new UnreachableException(),
            };
            parts[i] = $"{expr} {dir}";
        }
        return string.Join(", ", parts);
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
                    null => throw new UnreachableException(),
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
                null => throw new UnreachableException(),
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
                null => throw new UnreachableException(),
            };
        }

        if (node.Field is not { } fieldPath || !Identifiers.IsValidFieldPath(fieldPath))
        {
            return new QueryCompileError($"Filter field '{node.Field}' is invalid.");
        }

        var expr = SchemaCompiler.ResolveFieldExpression(schema, fieldPath, alias);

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
            var placeholders = new string[count];
            var idx = 0;
            foreach (var item in arr.EnumerateArray())
            {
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
        var targetTable = Identifiers.Quote(Identifiers.CollectionTable(targetSchema.Name));
        var localExpr = SchemaCompiler.ResolveFieldExpression(schema, rel.LocalField, alias);
        var targetExpr = SchemaCompiler.ResolveFieldExpression(targetSchema, rel.TargetField, subAlias);
        var joinCondition = $"{targetExpr} = {localExpr}";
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
