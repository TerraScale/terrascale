using System.Globalization;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

public readonly record struct QueryCompileError(string Message);

public static class QueryLimits
{
    public const int MaxInValues = 500;
    public const int MaxParameters = 1000;
    public const int MaxFilterNodes = 256;
    public const int MaxFilterDepth = 16;
    public const int MaxSortEntries = 16;
    public const int MaxIncludes = 16;
    public const int MaxRelationDepth = 4;
    public const int MaxIncludeLimit = 1000;
    public const long MaxIncludedBytes = 64L * 1024 * 1024;
    public const int IncludedDocumentChargeBytes = 128;
    public const int IncludedFieldChargeBytes = 8;
    public const int MaxGroupBy = 16;
    public const int MaxMetrics = 16;
    public const int MaxAggregateRows = 10_000;
    public const int MaxSearchQueryLength = 512;
    public const int MaxSearchTokens = 32;
    public const int MaxCursorLength = 4096;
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

internal static partial class QueryCompiler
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

    public static FieldType? DeclaredType(CollectionDefinition schema, string fieldPath)
    {
        if (fieldPath is "createdAt" or "updatedAt")
        {
            return FieldType.DateTime;
        }
        if (fieldPath == "id")
        {
            return FieldType.Text;
        }
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return null;
        }
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (string.Equals(schema.Fields[i].Name, fieldPath, StringComparison.Ordinal))
            {
                return schema.Fields[i].Type;
            }
        }
        return null;
    }

    private readonly record struct CompiledSql(string Sql);

    private readonly union CompileFragmentOutcome(CompiledSql, QueryCompileError);

    private static CompileFragmentOutcome CompileNode(
        CollectionDefinition schema,
        FilterNode? node,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        if (node is null)
        {
            return new QueryCompileError("Filter nodes cannot be null.");
        }
        if (++counter.Nodes > QueryLimits.MaxFilterNodes)
        {
            return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxFilterNodes} nodes.");
        }
        if (depth > QueryLimits.MaxFilterDepth)
        {
            return new QueryCompileError($"Filter nesting depth exceeds limit of {QueryLimits.MaxFilterDepth}.");
        }
        if (!Enum.IsDefined(node.Op))
        {
            return new QueryCompileError("Filter operator is not supported.");
        }

        if (node.Op is FilterOperator.And or FilterOperator.Or)
        {
            return CompileJunction(schema, node, allCollections, alias, parameters, counter, depth);
        }

        if (node.Op == FilterOperator.Not)
        {
            if (node.Children is not { Count: 1 } children)
            {
                return new QueryCompileError("Not operator requires exactly one child filter.");
            }
            var inner = CompileNode(schema, children[0], allCollections, alias, parameters, counter, depth + 1);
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

        if (string.IsNullOrWhiteSpace(node.Field))
        {
            return new QueryCompileError($"Operator '{node.Op}' requires a field.");
        }

        var fieldPath = node.Field;
        var resolved = SchemaCompiler.ResolveFieldExpression(schema, fieldPath, alias);
        return resolved switch
        {
            FieldExpression field => CompileLeaf(node, field.Sql, fieldPath, DeclaredType(schema, fieldPath), parameters, counter),
            FieldPathError err => new QueryCompileError($"Filter {err.Message}"),
        };
    }

    private static CompileFragmentOutcome CompileJunction(
        CollectionDefinition schema,
        FilterNode node,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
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
        if (counter.RelationDepth >= QueryLimits.MaxRelationDepth)
        {
            return new QueryCompileError($"Relation filter nesting exceeds limit of {QueryLimits.MaxRelationDepth}.");
        }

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

        counter.RelationDepth++;
        var subOutcome = CompileNode(targetSchema, relationFilter, allCollections, subAlias, parameters, counter, depth + 1);
        counter.RelationDepth--;
        return subOutcome switch
        {
            CompiledSql subSql => new CompiledSql($"EXISTS (SELECT 1 FROM {targetTable} {subAlias} WHERE {joinCondition} AND ({subSql.Sql}))"),
            QueryCompileError err => err,
        };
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

        public int Nodes { get; set; }

        public int RelationDepth { get; set; }

        public string NextParam() => $"@p{++_param}";

        public int NextAlias() => ++_alias;
    }

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.UnixEpoch;

    public static bool TryNormalizeTimestamp(string? raw, out string normalized)
    {
        if (raw is { Length: > 0 } && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            normalized = FormatTimestamp(parsed);
            return true;
        }
        normalized = string.Empty;
        return false;
    }

    public static bool IsFiniteOrNonNumeric(JsonElement element) =>
        element.ValueKind != JsonValueKind.Number
        || element.TryGetInt64(out _)
        || element.TryGetDouble(out var real) && double.IsFinite(real);
}
