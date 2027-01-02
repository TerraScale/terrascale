using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class QueryCompiler
{
    private const string JsonExtractPrefix = "json_extract(";
    private const string JsonTypePrefix = "json_type(";

    private readonly record struct FilterScalar(object? Value);

    private readonly union FilterScalarOutcome(FilterScalar, QueryCompileError);

    internal static string WrapFieldExpression(string expr, FieldType? type, CompiledCollection? compiled)
    {
        if (expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal))
        {
            return WrapJsonExtract(expr, compiled);
        }

        return type == FieldType.Json ? WrapJsonColumn(expr, compiled) : expr;
    }

    private static CompileFragmentOutcome CompileLeaf(
        CollectionDefinition schema,
        FilterNode node,
        string expr,
        string fieldPath,
        FieldType? type,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        expr = WrapFieldExpression(expr, type, counter.Compiled);
        var known = parameters.Count;
        return CompileLeafExpression(node, expr, fieldPath, type, parameters, counter) switch
        {
            CompiledSql sql => new CompiledSql(WithJsonTest(schema, node, expr, fieldPath, sql.Sql, parameters, known)),
            QueryCompileError error => error,
        };
    }

    private static CompileFragmentOutcome CompileLeafExpression(
        FilterNode node,
        string expr,
        string fieldPath,
        FieldType? type,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        if (node.Op == FilterOperator.IsNull)
        {
            return CompileIsNull(node, expr);
        }

        if (node.Op == FilterOperator.Exists)
        {
            return CompileExists(node, expr, counter.Compiled);
        }

        if (node.Op is FilterOperator.In or FilterOperator.NotIn)
        {
            return CompileMembership(node, expr, fieldPath, type, parameters, counter);
        }

        if (node.Value is not { ValueKind: not JsonValueKind.Undefined } val)
        {
            return new QueryCompileError($"Operator '{node.Op}' requires a value.");
        }

        if (node.Op is FilterOperator.Contains or FilterOperator.StartsWith or FilterOperator.EndsWith or FilterOperator.IContains)
        {
            return CompileText(node.Op, expr, type, val, parameters, counter);
        }

        if (node.Op == FilterOperator.ArrayContains)
        {
            return CompileArrayContains(expr, val, parameters, counter);
        }

        if (node.Op is FilterOperator.Eq or FilterOperator.Neq or FilterOperator.Gt or FilterOperator.Gte or FilterOperator.Lt or FilterOperator.Lte)
        {
            return CompileComparison(node.Op, expr, fieldPath, type, val, parameters, counter);
        }

        return new QueryCompileError($"Operator '{node.Op}' is not supported on a field.");
    }

    private static CompileFragmentOutcome CompileIsNull(FilterNode node, string expr)
    {
        var isNull = node.Value switch
        {
            null => (bool?)true,
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            { } => null,
        };
        if (isNull is not { } expectNull)
        {
            return new QueryCompileError("IsNull operator requires a boolean value.");
        }

        return new CompiledSql(expectNull ? $"{expr} IS NULL" : $"{expr} IS NOT NULL");
    }

    private static CompileFragmentOutcome CompileExists(FilterNode node, string expr, CompiledCollection? compiled = null)
    {
        var present = node.Value switch
        {
            null => (bool?)true,
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            { ValueKind: JsonValueKind.Null } => true,
            { } => null,
        };
        if (present is not { } expectPresent)
        {
            return new QueryCompileError("Exists operator requires a boolean value.");
        }

        expr = WrapJsonExtract(expr, compiled);
        var target = expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal)
            ? $"{JsonTypePrefix}{expr[JsonExtractPrefix.Length..]}"
            : expr;
        return new CompiledSql(expectPresent ? $"{target} IS NOT NULL" : $"{target} IS NULL");
    }

    private static CompileFragmentOutcome CompileComparison(
        FilterOperator op,
        string expr,
        string fieldPath,
        FieldType? type,
        JsonElement val,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        var scalarOutcome = NormalizeScalar(val, fieldPath, type);
        var scalar = scalarOutcome switch
        {
            FilterScalar s => s,
            QueryCompileError => (FilterScalar?)null,
        };
        if (scalar is not { } resolved)
        {
            return scalarOutcome switch
            {
                QueryCompileError err => err,
                FilterScalar => new QueryCompileError("Filter value could not be resolved."),
            };
        }

        if (resolved.Value is null)
        {
            if (op == FilterOperator.Eq)
            {
                return new CompiledSql($"{expr} IS NULL");
            }
            return op == FilterOperator.Neq
                ? new CompiledSql($"{expr} IS NOT NULL")
                : new QueryCompileError($"Operator '{op}' cannot compare null.");
        }

        var isJsonExtract = expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal);
        if (isJsonExtract && val.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            var jsonType = $"{JsonTypePrefix}{expr[JsonExtractPrefix.Length..]}";
            var boolType = val.ValueKind == JsonValueKind.True ? "'true'" : "'false'";
            if (op == FilterOperator.Eq)
            {
                var boolInt = val.ValueKind == JsonValueKind.True ? "1" : "0";
                return new CompiledSql($"({expr} = {boolInt} AND {jsonType} = {boolType})");
            }
            if (op == FilterOperator.Neq)
            {
                return new CompiledSql($"({jsonType} IS NULL OR {jsonType} <> {boolType})");
            }
        }

        if (parameters.Count + 1 > QueryLimits.MaxParameters)
        {
            return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxParameters} parameters.");
        }

        var param = counter.NextParam();
        parameters.Add((param, resolved.Value));
        if (isJsonExtract)
        {
            var jsonType = $"{JsonTypePrefix}{expr[JsonExtractPrefix.Length..]}";
            if (val.ValueKind == JsonValueKind.Number)
            {
                var numSql = op == FilterOperator.Eq ? $"({expr} = {param} AND {jsonType} IN ('integer', 'real'))"
                    : op == FilterOperator.Neq ? $"({expr} IS NULL OR {jsonType} NOT IN ('integer', 'real') OR {expr} <> {param})"
                    : op == FilterOperator.Gt ? $"({expr} > {param} AND {jsonType} IN ('integer', 'real'))"
                    : op == FilterOperator.Gte ? $"({expr} >= {param} AND {jsonType} IN ('integer', 'real'))"
                    : op == FilterOperator.Lt ? $"({expr} < {param} AND {jsonType} IN ('integer', 'real'))"
                    : $"({expr} <= {param} AND {jsonType} IN ('integer', 'real'))";
                return new CompiledSql(numSql);
            }
            if (val.ValueKind == JsonValueKind.String)
            {
                var strSql = op == FilterOperator.Eq ? $"({expr} = {param} AND {jsonType} = 'text')"
                    : op == FilterOperator.Neq ? $"({expr} IS NULL OR {jsonType} <> 'text' OR {expr} <> {param})"
                    : op == FilterOperator.Gt ? $"({expr} > {param} AND {jsonType} = 'text')"
                    : op == FilterOperator.Gte ? $"({expr} >= {param} AND {jsonType} = 'text')"
                    : op == FilterOperator.Lt ? $"({expr} < {param} AND {jsonType} = 'text')"
                    : $"({expr} <= {param} AND {jsonType} = 'text')";
                return new CompiledSql(strSql);
            }
            if (val.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                var ordOp = op == FilterOperator.Gt ? ">" : op == FilterOperator.Gte ? ">=" : op == FilterOperator.Lt ? "<" : "<=";
                return new CompiledSql($"({jsonType} IN ('true', 'false') AND {expr} {ordOp} {param})");
            }
        }

        var sql = op == FilterOperator.Eq ? $"{expr} = {param}"
            : op == FilterOperator.Neq ? $"({expr} IS NULL OR {expr} <> {param})"
            : op == FilterOperator.Gt ? $"{expr} > {param}"
            : op == FilterOperator.Gte ? $"{expr} >= {param}"
            : op == FilterOperator.Lt ? $"{expr} < {param}"
            : $"{expr} <= {param}";
        return new CompiledSql(sql);
    }

    private static CompileFragmentOutcome CompileMembership(
        FilterNode node,
        string expr,
        string fieldPath,
        FieldType? type,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        if (node.Value is not { ValueKind: JsonValueKind.Array } arr)
        {
            return new QueryCompileError($"{node.Op} operator requires an array value.");
        }
        var count = arr.GetArrayLength();
        if (count > QueryLimits.MaxInValues)
        {
            return new QueryCompileError($"{node.Op} operator accepts at most {QueryLimits.MaxInValues} values; got {count}.");
        }
        if (parameters.Count + count > QueryLimits.MaxParameters)
        {
            return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxParameters} parameters.");
        }

        if (expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal))
        {
            return CompileJsonExtractMembership(node.Op, expr, fieldPath, type, arr, parameters, counter);
        }

        var placeholders = new List<string>(count);
        var hasNull = false;
        foreach (var item in arr.EnumerateArray())
        {
            var scalarOutcome = NormalizeScalar(item, fieldPath, type);
            switch (scalarOutcome)
            {
                case QueryCompileError err:
                    return err;
                case FilterScalar { Value: null }:
                    hasNull = true;
                    break;
                case FilterScalar scalar:
                    var pName = counter.NextParam();
                    parameters.Add((pName, scalar.Value));
                    placeholders.Add(pName);
                    break;
            }
        }

        var list = string.Join(", ", placeholders);
        if (node.Op == FilterOperator.In)
        {
            var parts = new List<string>(2);
            if (placeholders.Count > 0)
            {
                parts.Add($"{expr} IN ({list})");
            }
            if (hasNull)
            {
                parts.Add($"{expr} IS NULL");
            }
            return new CompiledSql(parts.Count == 0 ? "1 = 0" : $"({string.Join(" OR ", parts)})");
        }

        if (hasNull)
        {
            return new CompiledSql(placeholders.Count > 0 ? $"({expr} IS NOT NULL AND {expr} NOT IN ({list}))" : $"{expr} IS NOT NULL");
        }
        return new CompiledSql(placeholders.Count > 0 ? $"({expr} IS NULL OR {expr} NOT IN ({list}))" : "1 = 1");
    }

    private static CompileFragmentOutcome CompileJsonExtractMembership(
        FilterOperator op,
        string expr,
        string fieldPath,
        FieldType? type,
        JsonElement arr,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        var hasNull = false;
        var hasTrue = false;
        var hasFalse = false;
        List<string>? numPlaceholders = null;
        List<string>? strPlaceholders = null;
        List<string>? otherPlaceholders = null;

        foreach (var item in arr.EnumerateArray())
        {
            var scalarOutcome = NormalizeScalar(item, fieldPath, type);
            switch (scalarOutcome)
            {
                case QueryCompileError err:
                    return err;
                case FilterScalar { Value: null }:
                    hasNull = true;
                    break;
                case FilterScalar scalar:
                    if (item.ValueKind == JsonValueKind.True)
                    {
                        hasTrue = true;
                    }
                    else if (item.ValueKind == JsonValueKind.False)
                    {
                        hasFalse = true;
                    }
                    else
                    {
                        var pName = counter.NextParam();
                        parameters.Add((pName, scalar.Value));
                        if (item.ValueKind == JsonValueKind.Number)
                        {
                            (numPlaceholders ??= []).Add(pName);
                        }
                        else if (item.ValueKind == JsonValueKind.String)
                        {
                            (strPlaceholders ??= []).Add(pName);
                        }
                        else
                        {
                            (otherPlaceholders ??= []).Add(pName);
                        }
                    }
                    break;
            }
        }

        var jsonType = $"{JsonTypePrefix}{expr[JsonExtractPrefix.Length..]}";
        var parts = new List<string>(6);
        if (hasTrue)
        {
            parts.Add($"({expr} = 1 AND {jsonType} = 'true')");
        }
        if (hasFalse)
        {
            parts.Add($"({expr} = 0 AND {jsonType} = 'false')");
        }
        if (numPlaceholders is { Count: > 0 })
        {
            parts.Add($"({expr} IN ({string.Join(", ", numPlaceholders)}) AND {jsonType} IN ('integer', 'real'))");
        }
        if (strPlaceholders is { Count: > 0 })
        {
            parts.Add($"({expr} IN ({string.Join(", ", strPlaceholders)}) AND {jsonType} = 'text')");
        }
        if (otherPlaceholders is { Count: > 0 })
        {
            parts.Add($"({expr} IN ({string.Join(", ", otherPlaceholders)}))");
        }

        if (op == FilterOperator.In)
        {
            if (hasNull)
            {
                parts.Add($"{expr} IS NULL");
            }
            return new CompiledSql(parts.Count == 0 ? "1 = 0" : $"({string.Join(" OR ", parts)})");
        }

        if (parts.Count == 0)
        {
            return new CompiledSql(hasNull ? $"{expr} IS NOT NULL" : "1 = 1");
        }

        var matchAny = string.Join(" OR ", parts);
        return new CompiledSql(hasNull
            ? $"({expr} IS NOT NULL AND COALESCE(NOT ({matchAny}), 1))"
            : $"COALESCE(NOT ({matchAny}), 1)");
    }

    private static CompileFragmentOutcome CompileText(
        FilterOperator op,
        string expr,
        FieldType? type,
        JsonElement val,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        if (val.ValueKind != JsonValueKind.String || val.GetString() is not { } text)
        {
            return new QueryCompileError($"Operator '{op}' requires a string value.");
        }
        if (text.Length == 0)
        {
            return new CompiledSql($"{expr} IS NOT NULL");
        }

        var pName = counter.NextParam();
        if (op == FilterOperator.IContains)
        {
            parameters.Add((pName, $"%{EscapeLike(text)}%"));
            return new CompiledSql($"{expr} LIKE {pName} ESCAPE '\\'");
        }

        parameters.Add((pName, text));
        if (op == FilterOperator.Contains)
        {
            return new CompiledSql($"instr({expr}, {pName}) > 0");
        }
        if (op == FilterOperator.StartsWith)
        {
            if (type is not (FieldType.Whole or FieldType.Real or FieldType.Bool)
                && parameters.Count < QueryLimits.MaxParameters
                && TryComputePrefixUpperBound(text, out var upperBound))
            {
                var pEnd = counter.NextParam();
                parameters.Add((pEnd, upperBound));
                if (expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal))
                {
                    var jsonType = $"{JsonTypePrefix}{expr[JsonExtractPrefix.Length..]}";
                    return new CompiledSql($"({expr} >= {pName} AND {expr} < {pEnd} AND {jsonType} = 'text')");
                }

                return new CompiledSql($"({expr} >= {pName} AND {expr} < {pEnd})");
            }

            return new CompiledSql($"substr({expr}, 1, length({pName})) = {pName}");
        }
        return new CompiledSql($"(length({expr}) >= length({pName}) AND substr({expr}, length({expr}) - length({pName}) + 1) = {pName})");
    }

    private static bool TryComputePrefixUpperBound(string prefix, out string upperBound)
    {
        Span<int> scalars = prefix.Length <= 128 ? stackalloc int[prefix.Length] : new int[prefix.Length];
        var count = 0;
        for (var i = 0; i < prefix.Length; )
        {
            if (!Rune.TryGetRuneAt(prefix, i, out var rune))
            {
                upperBound = string.Empty;
                return false;
            }

            scalars[count++] = rune.Value;
            i += rune.Utf16SequenceLength;
        }

        for (var i = count - 1; i >= 0; i--)
        {
            var codePoint = scalars[i];
            if (codePoint >= 0x10FFFF)
            {
                continue;
            }

            scalars[i] = codePoint == 0xD7FF ? 0xE000 : codePoint + 1;
            var utf16Len = 0;
            for (var j = 0; j <= i; j++)
            {
                utf16Len += scalars[j] <= 0xFFFF ? 1 : 2;
            }

            Span<char> chars = utf16Len <= 256 ? stackalloc char[utf16Len] : new char[utf16Len];
            var pos = 0;
            for (var j = 0; j <= i; j++)
            {
                pos += new Rune(scalars[j]).EncodeToUtf16(chars[pos..]);
            }

            upperBound = new string(chars[..pos]);
            return true;
        }

        upperBound = string.Empty;
        return false;
    }

    private static CompileFragmentOutcome CompileArrayContains(
        string expr,
        JsonElement val,
        List<(string Name, object? Value)> parameters,
        Counter counter)
    {
        if (val.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null)
        {
            return new QueryCompileError("ArrayContains operator requires a string, number or boolean value.");
        }
        if (!IsFiniteOrNonNumeric(val))
        {
            return new QueryCompileError("Numeric filter values must be finite.");
        }

        string jePredicate;
        if (val.ValueKind == JsonValueKind.True)
        {
            jePredicate = "je.type = 'true'";
        }
        else if (val.ValueKind == JsonValueKind.False)
        {
            jePredicate = "je.type = 'false'";
        }
        else
        {
            if (parameters.Count + 1 > QueryLimits.MaxParameters)
            {
                return new QueryCompileError($"Filter exceeds the maximum of {QueryLimits.MaxParameters} parameters.");
            }
            var pName = counter.NextParam();
            parameters.Add((pName, ToSqliteScalar(val)));
            jePredicate = val.ValueKind == JsonValueKind.Number
                ? $"je.type IN ('integer', 'real') AND je.value = {pName}"
                : $"je.type = 'text' AND je.value = {pName}";
        }

        if (expr.StartsWith(JsonExtractPrefix, StringComparison.Ordinal))
        {
            expr = WrapJsonExtract(expr, counter.Compiled);
            var jsonType = $"{JsonTypePrefix}{expr[JsonExtractPrefix.Length..]}";
            var safe = $"CASE WHEN {jsonType} = 'array' THEN {expr} ELSE '[]' END";
            return new CompiledSql($"({jsonType} = 'array' AND EXISTS (SELECT 1 FROM json_each({safe}) je WHERE {jePredicate}))");
        }

        var jsonExpr = WrapJsonColumn(expr, counter.Compiled);
        var colSafe = $"CASE WHEN json_valid({jsonExpr}) AND json_type({jsonExpr}) = 'array' THEN {jsonExpr} ELSE '[]' END";
        return new CompiledSql($"EXISTS (SELECT 1 FROM json_each({colSafe}) je WHERE {jePredicate})");
    }

    private static FilterScalarOutcome NormalizeScalar(JsonElement value, string fieldPath, FieldType? type)
    {
        if (!IsFiniteOrNonNumeric(value))
        {
            return new QueryCompileError("Numeric filter values must be finite.");
        }
        if (type == FieldType.DateTime && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            return value.ValueKind == JsonValueKind.String && TryNormalizeTimestamp(value.GetString(), out var normalized)
                ? new FilterScalar(normalized)
                : new QueryCompileError($"Filter value for '{fieldPath}' must be an ISO-8601 date-time string.");
        }
        return new FilterScalar(ToSqliteScalar(value));
    }

    public static object? ToSqliteScalar(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return element.ValueKind == JsonValueKind.True ? 1L : 0L;
        }
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt64(out var integer))
            {
                return integer;
            }
            return element.GetDouble();
        }
        return element.GetRawText();
    }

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
}
