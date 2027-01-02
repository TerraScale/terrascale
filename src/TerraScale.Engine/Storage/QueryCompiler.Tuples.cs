using System.Buffers;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class QueryCompiler
{
    public const int MaxTupleFields = 4;

    private static CompileFragmentOutcome CompileTupleMembership(
        CollectionDefinition schema,
        FilterNode node,
        IReadOnlyList<string> fields,
        string alias,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        if (node.Op is not (FilterOperator.In or FilterOperator.NotIn))
        {
            return new QueryCompileError($"'fields' is only valid with In and NotIn, not with {node.Op}.");
        }
        if (node.Field is not null)
        {
            return new QueryCompileError("A filter takes either 'field' or 'fields', not both.");
        }
        if (fields.Count is < 1 or > MaxTupleFields)
        {
            return new QueryCompileError($"'fields' takes between 1 and {MaxTupleFields} fields.");
        }
        var types = new FieldType?[fields.Count];
        var untyped = new bool[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(fields[i]) || fields.Take(i).Contains(fields[i], StringComparer.Ordinal))
            {
                return new QueryCompileError($"'fields' entry {i} must name a field once.");
            }
            types[i] = DeclaredType(schema, fields[i]);
        }
        var columns = TupleColumns(schema, fields, alias, untyped, counter.Compiled);
        if (columns is QueryCompileError columnError)
        {
            return columnError;
        }
        var expressions = columns switch { TupleColumnList outer => outer.Expressions, QueryCompileError => [] };
        if (node.Value is not { ValueKind: JsonValueKind.Array } tuples)
        {
            return new QueryCompileError($"{node.Op} with 'fields' requires an array of value arrays, one value per field.");
        }
        if (tuples.GetArrayLength() > QueryLimits.MaxInValues)
        {
            return new QueryCompileError($"{node.Op} with 'fields' accepts at most {QueryLimits.MaxInValues} value arrays; got {tuples.GetArrayLength()}.");
        }
        if (parameters.Count + 1 > QueryLimits.MaxParameters)
        {
            return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxParameters} parameters.");
        }
        var encoded = EncodeTuples(tuples, fields, types, untyped);
        if (encoded is QueryCompileError encodeError)
        {
            return encodeError;
        }
        var json = encoded switch { CompiledSql sql => sql.Sql, QueryCompileError => string.Empty };
        var pName = counter.NextParam();
        parameters.Add((pName, json));
        var left = expressions.Count == 1 ? expressions[0] : $"({string.Join(", ", expressions)})";
        var selected = new StringBuilder();
        for (var i = 0; i < expressions.Count; i++)
        {
            if (i > 0) { selected.Append(", "); }
            selected.Append("value ->> ").Append(i);
        }
        var list = $"(SELECT {selected} FROM json_each({pName}))";
        if (node.Op == FilterOperator.NotIn)
        {
            return new CompiledSql($"COALESCE({left} NOT IN {list}, 1)");
        }
        if (counter.RowsKnown || !untyped.Any(static flag => flag) || !HasLeadingIndex(schema, fields))
        {
            return new CompiledSql($"({left} IN {list})");
        }
        var inner = $"{alias}_g";
        var each = $"{alias}_j";
        var innerColumns = TupleColumns(schema, fields, inner, new bool[fields.Count], counter.Compiled);
        var innerExpressions = innerColumns switch { TupleColumnList found => found.Expressions, QueryCompileError => [] };
        var outerId = SchemaCompiler.ResolveFieldExpression(schema, "id", alias);
        var innerId = SchemaCompiler.ResolveFieldExpression(schema, "id", inner);
        if (innerExpressions.Count != expressions.Count || outerId is not FieldExpression outerKey || innerId is not FieldExpression innerKey)
        {
            return new CompiledSql($"({left} IN {list})");
        }
        var on = string.Join(" AND ", innerExpressions.Select((expr, k) => $"{expr} = {each}.value ->> {k}"));
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        return new CompiledSql($"({outerKey.Sql} IN (SELECT {innerKey.Sql} FROM json_each({pName}) {each} JOIN {table} {inner} ON {on}))");
    }

    private sealed record TupleColumnList(List<string> Expressions);

    private readonly union TupleColumnsOutcome(TupleColumnList, QueryCompileError);

    private static TupleColumnsOutcome TupleColumns(
        CollectionDefinition schema,
        IReadOnlyList<string> fields,
        string alias,
        bool[] untyped,
        CompiledCollection? compiled)
    {
        var expressions = new List<string>(fields.Count * 2);
        for (var i = 0; i < fields.Count; i++)
        {
            switch (SchemaCompiler.ResolveFieldExpression(schema, fields[i], alias))
            {
                case FieldExpression expr:
                    var wrapped = WrapFieldExpression(expr.Sql, DeclaredType(schema, fields[i]), compiled);
                    expressions.Add(wrapped);
                    if (wrapped.StartsWith(JsonExtractPrefix, StringComparison.Ordinal))
                    {
                        untyped[i] = true;
                        expressions.Add($"CASE {JsonTypePrefix}{wrapped[JsonExtractPrefix.Length..]} WHEN 'true' THEN 'b' WHEN 'false' THEN 'b' WHEN 'integer' THEN 'n' WHEN 'real' THEN 'n' WHEN 'text' THEN 't' END");
                    }
                    break;
                case FieldPathError err:
                    return new QueryCompileError($"Filter {err.Message}");
            }
        }
        return new TupleColumnList(expressions);
    }

    private static bool HasLeadingIndex(CollectionDefinition schema, IReadOnlyList<string> fields) =>
        schema.Indexes.Any(index => index.Fields.Count > 0 && fields.Contains(index.Fields[0], StringComparer.Ordinal))
        || schema.Fields.Any(field => field.Unique && fields.Contains(field.Name, StringComparer.Ordinal));

    private static CompileFragmentOutcome EncodeTuples(JsonElement tuples, IReadOnlyList<string> fields, FieldType?[] types, bool[] untyped)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            var index = 0;
            foreach (var tuple in tuples.EnumerateArray())
            {
                if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() != fields.Count)
                {
                    return new QueryCompileError($"Value array {index} must hold exactly {fields.Count} values, one per field.");
                }
                writer.WriteStartArray();
                var position = 0;
                foreach (var item in tuple.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        return new QueryCompileError($"Value array {index} has a value for '{fields[position]}' that is not a string, number or boolean.");
                    }
                    switch (NormalizeScalar(item, fields[position], types[position]))
                    {
                        case QueryCompileError err:
                            return err;
                        case FilterScalar { Value: null }:
                            return new QueryCompileError($"Value array {index} has a null for '{fields[position]}'; use IsNull to match missing values.");
                        case FilterScalar { Value: string text }:
                            writer.WriteStringValue(text);
                            break;
                        case FilterScalar { Value: long whole }:
                            writer.WriteNumberValue(whole);
                            break;
                        case FilterScalar { Value: double real }:
                            writer.WriteNumberValue(real);
                            break;
                        case FilterScalar:
                            return new QueryCompileError($"Value array {index} has a value for '{fields[position]}' that is not a string, number or boolean.");
                    }
                    if (untyped[position])
                    {
                        writer.WriteStringValue(item.ValueKind is JsonValueKind.True or JsonValueKind.False ? "b" : item.ValueKind == JsonValueKind.Number ? "n" : "t");
                    }
                    position++;
                }
                writer.WriteEndArray();
                index++;
            }
            writer.WriteEndArray();
        }
        return new CompiledSql(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }
}
