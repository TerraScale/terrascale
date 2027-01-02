using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class QueryCompiler
{
    private const string JsonPathSeparator = ", '$.";
    private const string JsonPathEnd = "')";
    private const int MaxJsonTestValues = 64;

    private readonly record struct JsonTestCall(JsonTest Test, JsonLiterals Literals = JsonLiterals.None);

    private static string WithJsonTest(
        CollectionDefinition schema,
        FilterNode node,
        string expr,
        string fieldPath,
        string original,
        List<(string Name, object? Value)> parameters,
        int known)
    {
        if (!NativeFunctions.AreRegistered
            || !expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal)
            || !expr.EndsWith(JsonPathEnd, StringComparison.Ordinal)
            || expr.IndexOf(JsonPathSeparator, StringComparison.Ordinal) is not (> 0 and var separator)
            || HasDeclaredIndex(schema, fieldPath)
            || JsonTestFor(node) is not { } call)
        {
            return original;
        }

        var target = expr.AsSpan(JsonExtractPrefix.Length, separator - JsonExtractPrefix.Length);
        if (target.StartsWith("ts_json(") && target.Length > 8 && target[^1] == ')')
        {
            target = target["ts_json(".Length..^1];
        }

        var sql = new StringBuilder("COALESCE(", original.Length + expr.Length + 64);
        sql.Append(JsonFilter.FunctionName).Append('(')
            .Append(target)
            .Append(", '")
            .Append(expr.AsSpan(separator + JsonPathSeparator.Length, expr.Length - separator - JsonPathSeparator.Length - JsonPathEnd.Length))
            .Append("', ")
            .Append(((int)call.Test).ToString(CultureInfo.InvariantCulture))
            .Append(", ")
            .Append(((int)call.Literals).ToString(CultureInfo.InvariantCulture));
        for (var i = known; i < parameters.Count; i++)
        {
            sql.Append(", ").Append(parameters[i].Name);
        }

        return sql.Append("), ").Append(original).Append(')').ToString();
    }

    internal static bool HasDeclaredIndex(CollectionDefinition schema, string fieldPath)
    {
        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            var fields = schema.Indexes[i].Fields;
            if (fields.Count > 0 && string.Equals(fields[0], fieldPath, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonTestCall? JsonTestFor(FilterNode node)
    {
        var kind = node.Value?.ValueKind ?? JsonValueKind.Undefined;
        return node.Op switch
        {
            FilterOperator.IsNull => new(kind == JsonValueKind.False ? JsonTest.Present : JsonTest.Missing),
            FilterOperator.Exists => new(kind == JsonValueKind.False ? JsonTest.NotExists : JsonTest.Exists),
            FilterOperator.Eq when kind == JsonValueKind.Null => new(JsonTest.Missing),
            FilterOperator.Neq when kind == JsonValueKind.Null => new(JsonTest.Present),
            FilterOperator.Eq when IsScalar(kind) => new(JsonTest.Equal, LiteralsOf(kind)),
            FilterOperator.Neq when IsScalar(kind) => new(JsonTest.NotEqual, LiteralsOf(kind)),
            FilterOperator.Gt when IsOrdered(kind) => new(JsonTest.Greater),
            FilterOperator.Gte when IsOrdered(kind) => new(JsonTest.GreaterOrEqual),
            FilterOperator.Lt when IsOrdered(kind) => new(JsonTest.Less),
            FilterOperator.Lte when IsOrdered(kind) => new(JsonTest.LessOrEqual),
            FilterOperator.In when kind == JsonValueKind.Array => MembershipTest(JsonTest.In, node.Value),
            FilterOperator.NotIn when kind == JsonValueKind.Array => MembershipTest(JsonTest.NotIn, node.Value),
            FilterOperator.ArrayContains when IsScalar(kind) => new(JsonTest.ArrayContains, LiteralsOf(kind)),
            FilterOperator.Contains or FilterOperator.StartsWith or FilterOperator.EndsWith or FilterOperator.IContains
                when kind == JsonValueKind.String => new(TextTest(node)),
            _ => null,
        };
    }

    private static JsonTest TextTest(FilterNode node) => node.Value is { } value && value.ValueEquals(string.Empty)
        ? JsonTest.Present
        : node.Op switch
        {
            FilterOperator.StartsWith => JsonTest.StartsWith,
            FilterOperator.EndsWith => JsonTest.EndsWith,
            FilterOperator.IContains => JsonTest.ContainsIgnoreCase,
            _ => JsonTest.Contains,
        };

    private static JsonTestCall? MembershipTest(JsonTest test, JsonElement? values)
    {
        if (values is not { } array || array.GetArrayLength() > MaxJsonTestValues)
        {
            return null;
        }

        var literals = JsonLiterals.None;
        foreach (var item in array.EnumerateArray())
        {
            if (!IsScalar(item.ValueKind) && item.ValueKind != JsonValueKind.Null)
            {
                return null;
            }

            literals |= LiteralsOf(item.ValueKind);
        }

        return new(test, literals);
    }

    private static JsonLiterals LiteralsOf(JsonValueKind kind) => kind switch
    {
        JsonValueKind.True => JsonLiterals.True,
        JsonValueKind.False => JsonLiterals.False,
        JsonValueKind.Null => JsonLiterals.Null,
        _ => JsonLiterals.None,
    };

    private static bool IsScalar(JsonValueKind kind) =>
        kind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

    private static bool IsOrdered(JsonValueKind kind) => kind is JsonValueKind.String or JsonValueKind.Number;
}
