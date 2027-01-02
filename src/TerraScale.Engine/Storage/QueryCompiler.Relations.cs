using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class QueryCompiler
{
    private const int FewRelated = 4096;
    private const int FewRelatedOfKnownRows = 64;
    private const int FirstRelated = 1024;
    private const int LongestRepeatedFilter = 8192;

    private enum KeyKind
    {
        Text,
        Number,
        Untyped,
    }

    private readonly record struct RelatedSide(string Table, string Alias, string Key, string Local, string Probe, string? Source);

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
                FieldExpression targetExpr => CompileRelated(
                    schema,
                    targetSchema,
                    rel.TargetField,
                    SideOf(
                        schema,
                        rel,
                        targetSchema,
                        subAlias,
                        alias,
                        WrapFieldExpression(localExpr.Sql, DeclaredType(schema, rel.LocalField), counter.Compiled),
                        WrapFieldExpression(
                            targetExpr.Sql,
                            DeclaredType(targetSchema, rel.TargetField),
                            string.Equals(rel.TargetCollection, schema.Name, StringComparison.Ordinal) ? counter.Compiled : null)),
                    relationFilter,
                    allCollections,
                    parameters,
                    counter,
                    depth),
            },
        };
    }

    private static CompileFragmentOutcome CompileRelated(
        CollectionDefinition source,
        CollectionDefinition target,
        string targetField,
        RelatedSide side,
        FilterNode? filter,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections,
        List<(string Name, object? Value)> parameters,
        Counter counter,
        int depth)
    {
        var oneRow = counter is { OneRow: true, RelationDepth: 0 };
        if (filter is null)
        {
            return new CompiledSql(side.Probe.Length > 0 || oneRow ? RelatedByKey(side, string.Empty) : RelatedByList(side, string.Empty, ownIndex: false));
        }

        var few = oneRow || counter is { RowsKnown: true, RelationDepth: 0 } ? FewRelatedOfKnownRows : FewRelated;
        var unique = IsUnique(target, targetField);
        var ownIndex = !unique && FilterMayTakeOwnIndex(target, filter, targetField);
        var probe = counter.Probe;
        var prevCompiled = counter.Compiled;
        counter.HasRelation = true;
        counter.Probe = NamesKey(target, filter) ? null : probe;
        counter.Compiled = string.Equals(target.Name, source.Name, StringComparison.Ordinal) ? prevCompiled : null;
        counter.RelationDepth++;
        CompileFragmentOutcome compiled;
        try
        {
            compiled = CompileNode(target, filter, allCollections, side.Alias, parameters, counter, depth + 1);
        }
        finally
        {
            counter.RelationDepth--;
            counter.Probe = probe;
            counter.Compiled = prevCompiled;
        }
        return compiled switch
        {
            CompiledSql sql when StartsAtRelated(side, sql.Sql, parameters, counter) => new CompiledSql($"({side.Local} IS NOT NULL AND {side.Local} IN ({RelatedKeys(side, side.Table, sql.Sql)}))"),
            CompiledSql sql when side.Probe.Length == 0 && !oneRow => new CompiledSql(RelatedByList(side, sql.Sql, ownIndex)),
            CompiledSql sql when side.Probe.Length == 0 || !ownIndex => new CompiledSql(RelatedByKey(side, $" AND {(unique ? "+" : string.Empty)}({sql.Sql})")),
            CompiledSql sql => new CompiledSql(RelatedByFilterOrKey(side, sql.Sql, few)),
            QueryCompileError err => err,
        };
    }

    private static bool StartsAtRelated(RelatedSide side, string filter, List<(string Name, object? Value)> parameters, Counter counter) =>
        counter.Probe is { } probe
        && side.Source is { } source
        && probe.Finishes($"SELECT COUNT(*) FROM {side.Table} {side.Alias} LEFT JOIN {source} ON {side.Local} = {side.Key} WHERE ({filter});", parameters);

    private static string RelatedByKey(RelatedSide side, string filter) =>
        $"EXISTS (SELECT 1 FROM {side.Table} {side.Alias} WHERE {(side.Probe.Length > 0 ? side.Probe : $"{side.Key} = {side.Local}")}{filter})";

    private static string RelatedKeys(RelatedSide side, string source, string filter) =>
        $"SELECT {side.Key} FROM {source} {side.Alias} WHERE {(filter.Length > 0 ? $"({filter}) AND " : string.Empty)}{side.Key} IS NOT NULL";

    private static string RelatedByList(RelatedSide side, string filter, bool ownIndex)
    {
        var keys = RelatedKeys(side, side.Table, filter);
        var all = $"{side.Local} IN ({keys})";
        if (filter.Length > LongestRepeatedFilter)
        {
            return $"({side.Local} IS NOT NULL AND {all})";
        }

        return ownIndex
            ? $"({side.Local} IS NOT NULL AND ({FirstOf(side, keys, FirstRelated)} AND {all})))"
            : $"({side.Local} IS NOT NULL AND ({side.Local} IN ({RelatedKeys(side, $"(SELECT * FROM {side.Table} LIMIT {FirstRelated})", filter)}) OR {all}))";
    }

    private static string RelatedByFilterOrKey(RelatedSide side, string filter, int few) =>
        filter.Length > LongestRepeatedFilter
            ? RelatedByKey(side, $" AND +({filter})")
            : $"({side.Local} IS NOT NULL AND ({FirstOf(side, RelatedKeys(side, side.Table, filter), few)} AND {RelatedByKey(side, $" AND +({filter})")})))";

    private static string FirstOf(RelatedSide side, string keys, int count) =>
        $"{side.Local} IN ({keys} LIMIT {count}) OR ((SELECT COUNT(*) FROM ({keys} LIMIT {count})) = {count}";

    private static RelatedSide SideOf(
        CollectionDefinition source, ResolvedRelation rel, CollectionDefinition target, string alias, string sourceAlias, string local, string key)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(target.Name));
        var probe = !HasKeyIndex(target, rel.TargetField)
            ? string.Empty
            : (KindOf(target, rel.TargetField), KindOf(source, rel.LocalField)) switch
            {
                (KeyKind.Text, KeyKind.Number) or (KeyKind.Untyped, KeyKind.Number) => string.Empty,
                (KeyKind.Untyped, KeyKind.Text) =>
                    $"{key} IN ({local}, CASE WHEN CAST({local} AS NUMERIC) = {local} THEN CAST({local} AS NUMERIC) END) AND {key} = {local}",
                _ => $"{key} = {local}",
            };
        var from = HasKeyIndex(source, rel.LocalField) ? $"{Identifiers.Quote(Identifiers.CollectionTable(source.Name))} {sourceAlias}" : null;
        return new RelatedSide(table, alias, key, local, probe, from);
    }

    private static KeyKind KindOf(CollectionDefinition schema, string field) => DeclaredType(schema, field) switch
    {
        null => KeyKind.Untyped,
        FieldType.Whole or FieldType.Real or FieldType.Bool => KeyKind.Number,
        FieldType.Text or FieldType.DateTime or FieldType.Json or FieldType.Ref => KeyKind.Text,
        _ => KeyKind.Untyped,
    };

    private static bool HasKeyIndex(CollectionDefinition schema, string field) =>
        field == "id"
        || HasLeadingIndex(schema, [field])
        || schema.Fields.Any(declared => declared.Type == FieldType.Ref && string.Equals(declared.Name, field, StringComparison.Ordinal));

    private static bool IsUnique(CollectionDefinition schema, string field) =>
        field == "id"
        || schema.Fields.Any(declared => declared.Unique && string.Equals(declared.Name, field, StringComparison.Ordinal))
        || schema.Indexes.Any(index => index is { Unique: true, Fields: [var only] } && string.Equals(only, field, StringComparison.Ordinal));

    private static bool NamesOneRow(CollectionDefinition schema, FilterNode node) =>
        node.Op == FilterOperator.And
            ? node.Children?.Any(child => child is not null && NamesOneRow(schema, child)) ?? false
            : node is { Op: FilterOperator.Eq, Field: { } field, Value: { ValueKind: not System.Text.Json.JsonValueKind.Null } } && IsUnique(schema, field);

    private static bool FilterMayTakeOwnIndex(CollectionDefinition schema, FilterNode filter, string key)
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        AddExactFields(filter, exact);
        return !HasPairIndex(schema, exact, key) && NamesOtherIndex(schema, filter, key);
    }

    private static bool HasPairIndex(CollectionDefinition schema, HashSet<string> exact, string key) =>
        schema.Mode != CollectionMode.Schemaless
        && schema.Indexes.Any(index => index.Fields is [var first, var second, ..]
            && ((string.Equals(first, key, StringComparison.Ordinal) && exact.Contains(second))
                || (string.Equals(second, key, StringComparison.Ordinal) && exact.Contains(first))));

    public static bool WalksIndex(CompiledCollection compiled, string? field) =>
        WalksIndex(compiled.Schema, field, compiled.HasCreatedAtIndex);

    public static bool WalksIndex(CollectionDefinition schema, string? field) =>
        WalksIndex(schema, field, HasLeadingIndex(schema, ["createdAt"]));

    public static bool WalksIndex(CollectionDefinition schema, string? field, bool hasCreatedAtIndex) =>
        field is null || (field == "createdAt" ? hasCreatedAtIndex : HasKeyIndex(schema, field));

    private static bool NamesKey(CollectionDefinition schema, FilterNode node) => node.Op switch
    {
        FilterOperator.And => node.Children?.Any(child => child is not null && NamesKey(schema, child)) ?? false,
        FilterOperator.Eq or FilterOperator.In or FilterOperator.Between or FilterOperator.Gt or FilterOperator.Gte or FilterOperator.Lt or FilterOperator.Lte =>
            node.Field is { } field && WalksIndex(schema, field),
        _ => false,
    };

    private static bool NamesOtherIndex(CollectionDefinition schema, FilterNode node, string key) => node.Op switch
    {
        FilterOperator.And or FilterOperator.Or => node.Children?.Any(child => child is not null && NamesOtherIndex(schema, child, key)) ?? false,
        FilterOperator.Eq or FilterOperator.In or FilterOperator.IsNull or FilterOperator.Exists => node.Fields is { } fields
            ? fields.Any(field => LeadsOtherIndex(schema, field, key))
            : node.Field is { } single && LeadsOtherIndex(schema, single, key),
        _ => false,
    };

    private static bool LeadsOtherIndex(CollectionDefinition schema, string field, string key) =>
        field != "id" && !string.Equals(field, key, StringComparison.Ordinal) && HasKeyIndex(schema, field);

    private static void AddExactFields(FilterNode node, HashSet<string> exact)
    {
        if (node.Op == FilterOperator.Eq && node.Field is { } field)
        {
            exact.Add(field);
        }
        else if (node.Op == FilterOperator.And && node.Children is { } children)
        {
            foreach (var child in children)
            {
                if (child is not null)
                {
                    AddExactFields(child, exact);
                }
            }
        }
    }
}
