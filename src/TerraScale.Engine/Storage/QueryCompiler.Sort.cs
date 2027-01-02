using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly record struct SortKey(string Field, string Sql, bool Descending, IReadOnlyList<(string Name, object? Value)>? Parameters = null);

internal readonly union BuildSortKeysOutcome(IReadOnlyList<SortKey>, QueryCompileError);

internal readonly record struct CursorPredicate(string Sql, IReadOnlyList<(string Name, object? Value)> Parameters);

internal readonly union DecodeCursorOutcome(CursorPredicate, QueryCompileError);

internal static partial class QueryCompiler
{
    private const string CursorSortProperty = "s";

    private const string CursorValuesProperty = "v";

    public static BuildOrderByOutcome BuildOrderBy(CollectionDefinition schema, IReadOnlyList<SortSpec>? sorts, string alias, CompiledCollection? compiled = null)
    {
        var keys = BuildSortKeys(schema, sorts, alias, compiled: compiled);
        return keys switch
        {
            IReadOnlyList<SortKey> list => new CompiledOrderBy(OrderBySql(list)),
            QueryCompileError err => err,
        };
    }

    public static string KeyColumnsSql(IReadOnlyList<SortKey> keys)
    {
        if (keys.Count == 1)
        {
            return keys[0].Sql;
        }
        if (keys.Count == 2)
        {
            return string.Concat(keys[0].Sql, ", ", keys[1].Sql);
        }

        var parts = new string[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            parts[i] = keys[i].Sql;
        }
        return string.Join(", ", parts);
    }

    public static string OrderBySql(IReadOnlyList<SortKey> keys)
    {
        if (keys.Count == 1)
        {
            return string.Concat(keys[0].Sql, keys[0].Descending ? " DESC" : " ASC");
        }
        if (keys.Count == 2)
        {
            return string.Concat(
                keys[0].Sql,
                keys[0].Descending ? " DESC, " : " ASC, ",
                keys[1].Sql,
                keys[1].Descending ? " DESC" : " ASC");
        }

        var parts = new string[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            parts[i] = $"{keys[i].Sql} {(keys[i].Descending ? "DESC" : "ASC")}";
        }
        return string.Join(", ", parts);
    }

    public static IReadOnlyList<SortKey> SuppressIdIndexScan(IReadOnlyList<SortKey> keys)
    {
        if (keys.Count == 0)
        {
            return keys;
        }

        if (keys.Count == 1)
        {
            return [keys[0] with { Sql = $"+{keys[0].Sql}" }];
        }

        var suppressed = new SortKey[keys.Count];
        suppressed[0] = keys[0] with { Sql = $"+{keys[0].Sql}" };
        for (var i = 1; i < keys.Count; i++)
        {
            suppressed[i] = keys[i];
        }
        return suppressed;
    }

    public static bool ShouldSuppressIdIndexScan(
        CollectionDefinition schema,
        CompiledCollection? compiled,
        QueryRequest request,
        IReadOnlyList<SortKey> keys) =>
        request is { Where: not null, Cursor: null }
        && keys.Count == 1
        && string.Equals(keys[0].Field, "id", StringComparison.Ordinal)
        && IsSelectiveUnindexedFilter(schema, compiled, request.Where, depth: 0);

    private static bool IsSelectiveUnindexedFilter(
        CollectionDefinition schema,
        CompiledCollection? compiled,
        FilterNode node,
        int depth)
    {
        if (depth > QueryLimits.MaxFilterDepth || node.Args is not null || node.Op is FilterOperator.Relation or FilterOperator.Not)
        {
            return false;
        }

        if (node.Op == FilterOperator.And)
        {
            if (node.Children is not { Count: > 0 } children)
            {
                return false;
            }

            var hasSelective = false;
            for (var i = 0; i < children.Count; i++)
            {
                if (children[i] is not { } child)
                {
                    return false;
                }
                if (CanUseIndex(schema, compiled, child, depth + 1))
                {
                    return false;
                }
                if (IsSelectiveUnindexedFilter(schema, compiled, child, depth + 1))
                {
                    hasSelective = true;
                }
            }
            return hasSelective;
        }

        if (node.Op == FilterOperator.Or)
        {
            if (node.Children is not { Count: > 0 } children)
            {
                return false;
            }

            for (var i = 0; i < children.Count; i++)
            {
                if (children[i] is not { } child || !IsSelectiveUnindexedFilter(schema, compiled, child, depth + 1))
                {
                    return false;
                }
            }
            return true;
        }

        if (node.Fields is { Count: > 0 } tupleFields)
        {
            return node.Op == FilterOperator.In && !HasUsableIndexForField(schema, compiled, tupleFields[0]);
        }

        if (node.Field is { } field)
        {
            if (HasUsableIndexForField(schema, compiled, field))
            {
                return false;
            }

            return node.Op is FilterOperator.Eq
                or FilterOperator.In
                or FilterOperator.Contains
                or FilterOperator.IContains
                or FilterOperator.StartsWith
                or FilterOperator.EndsWith
                or FilterOperator.ArrayContains;
        }

        return false;
    }

    private static bool CanUseIndex(
        CollectionDefinition schema,
        CompiledCollection? compiled,
        FilterNode node,
        int depth)
    {
        if (depth > QueryLimits.MaxFilterDepth || node.Args is not null || node.Op == FilterOperator.Not)
        {
            return false;
        }

        if (node.Op == FilterOperator.Relation)
        {
            return true;
        }

        if (node.Op == FilterOperator.And)
        {
            if (node.Children is not { Count: > 0 } children)
            {
                return false;
            }

            for (var i = 0; i < children.Count; i++)
            {
                if (children[i] is { } child && CanUseIndex(schema, compiled, child, depth + 1))
                {
                    return true;
                }
            }
            return false;
        }

        if (node.Op == FilterOperator.Or)
        {
            if (node.Children is not { Count: > 0 } children)
            {
                return false;
            }

            for (var i = 0; i < children.Count; i++)
            {
                if (children[i] is not { } child || !CanUseIndex(schema, compiled, child, depth + 1))
                {
                    return false;
                }
            }
            return true;
        }

        if (node.Fields is { Count: > 0 } tupleFields)
        {
            return node.Op == FilterOperator.In && HasUsableIndexForField(schema, compiled, tupleFields[0]);
        }

        if (node.Field is { } field)
        {
            return node.Op is FilterOperator.Eq
                    or FilterOperator.In
                    or FilterOperator.Gt
                    or FilterOperator.Gte
                    or FilterOperator.Lt
                    or FilterOperator.Lte
                    or FilterOperator.Between
                    or FilterOperator.IsNull
                    or FilterOperator.StartsWith
                && HasUsableIndexForField(schema, compiled, field);
        }

        return false;
    }

    private static bool HasUsableIndexForField(
        CollectionDefinition schema,
        CompiledCollection? compiled,
        string field)
    {
        if (string.Equals(field, "id", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(field, "createdAt", StringComparison.Ordinal))
        {
            return compiled?.HasCreatedAtIndex ?? HasDeclaredIndex(schema, "createdAt");
        }

        if (schema.Mode != CollectionMode.Schemaless)
        {
            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var declared = schema.Fields[i];
                if (string.Equals(declared.Name, field, StringComparison.Ordinal))
                {
                    if (declared.Unique || declared.Type == FieldType.Ref)
                    {
                        return true;
                    }
                    break;
                }
            }
        }

        return HasDeclaredIndex(schema, field);
    }

    public static BuildSortKeysOutcome BuildSortKeys(
        CollectionDefinition schema,
        IReadOnlyList<SortSpec>? sorts,
        string alias,
        IReadOnlyDictionary<string, CollectionDefinition>? expressionCollections = null,
        CompiledCollection? compiled = null)
    {
        var count = sorts?.Count ?? 0;
        if (count > QueryLimits.MaxSortEntries)
        {
            return new QueryCompileError($"Sort accepts at most {QueryLimits.MaxSortEntries} entries; got {count}.");
        }

        var keys = new List<SortKey>(count + 1);
        var hasId = false;
        for (var i = 0; i < count; i++)
        {
            if (sorts![i] is not { } sort || string.IsNullOrWhiteSpace(sort.Field))
            {
                return new QueryCompileError($"Sort entry {i} must name a field.");
            }
            if (!Enum.IsDefined(sort.Direction))
            {
                return new QueryCompileError($"Sort entry {i} has an unsupported direction.");
            }

            if (sort.Expr is { } sortExpr)
            {
                if (expressionCollections is null)
                {
                    return new QueryCompileError($"Sort entry {i} uses an expression; sorting by an expression is available in query only.");
                }
                var compiledKey = CompileSortExpression(schema, expressionCollections, sortExpr, sort, alias, i, compiled);
                if (compiledKey is QueryCompileError keyError)
                {
                    return keyError;
                }
                keys.Add(compiledKey switch { SortKey key => key, QueryCompileError => default });
                continue;
            }

            var resolved = SchemaCompiler.ResolveFieldExpression(schema, sort.Field, alias);
            var error = resolved switch
            {
                FieldExpression expr => AddSortKey(keys, new SortKey(sort.Field, WrapFieldExpression(expr.Sql, DeclaredType(schema, sort.Field), compiled), sort.Direction == SortDirection.Desc)),
                FieldPathError err => new QueryCompileError($"Sort {err.Message}"),
            };
            if (error is { } failed)
            {
                return failed;
            }

            hasId |= string.Equals(sort.Field, "id", StringComparison.Ordinal);
        }

        if (!hasId)
        {
            var descending = keys.Count > 0 && keys[^1].Descending;
            keys.Add(new SortKey("id", string.IsNullOrEmpty(alias) ? "id" : $"{alias}.id", Descending: descending));
        }

        return keys;
    }

    private static QueryCompileError? AddSortKey(List<SortKey> keys, SortKey key)
    {
        keys.Add(key);
        return null;
    }

    public static string EncodeCursor(IReadOnlyList<SortKey> keys, IReadOnlyList<object?> values)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            writer.WriteStartObject();
            writer.WriteString("s"u8, SortFingerprint(keys));
            writer.WriteStartArray("v"u8);
            for (var i = 0; i < values.Count; i++)
            {
                WriteCursorValue(writer, values[i]);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return Base64Url.EncodeToString(buffer.WrittenSpan);
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static void WriteCursorValue(Utf8JsonWriter writer, object? value)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else if (value is long l)
        {
            writer.WriteNumberValue(l);
        }
        else if (value is double d && double.IsFinite(d))
        {
            writer.WriteNumberValue(d);
        }
        else if (value is string s)
        {
            writer.WriteStringValue(s);
        }
        else if (value is byte[] bytes)
        {
            writer.WriteStringValue(Convert.ToBase64String(bytes));
        }
        else
        {
            writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
    }

    public static DecodeCursorOutcome DecodeCursor(string cursor, IReadOnlyList<SortKey> keys)
    {
        if (cursor.Length is 0 or > QueryLimits.MaxCursorLength || !Base64Url.IsValid(cursor))
        {
            return new QueryCompileError("Cursor is invalid.");
        }

        var maxDecodedLen = Base64Url.GetMaxDecodedLength(cursor.Length);
        byte[]? rented = null;
        Span<byte> decoded = maxDecodedLen <= 512
            ? stackalloc byte[512]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxDecodedLen));
        try
        {
            if (!Base64Url.TryDecodeFromChars(cursor, decoded, out var written))
            {
                return new QueryCompileError("Cursor is invalid.");
            }

            JsonElement root;
            try
            {
                var reader = new Utf8JsonReader(decoded[..written]);
                root = JsonElement.ParseValue(ref reader);
                if (reader.Read())
                {
                    return new QueryCompileError("Cursor is invalid.");
                }
            }
            catch (JsonException)
            {
                return new QueryCompileError("Cursor is invalid.");
            }

            return BuildCursorPredicate(root, keys);
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static DecodeCursorOutcome BuildCursorPredicate(JsonElement root, IReadOnlyList<SortKey> keys)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(CursorSortProperty, out var sort)
            || sort.ValueKind != JsonValueKind.String
            || !string.Equals(sort.GetString(), SortFingerprint(keys), StringComparison.Ordinal)
            || !root.TryGetProperty(CursorValuesProperty, out var values)
            || values.ValueKind != JsonValueKind.Array
            || values.GetArrayLength() != keys.Count)
        {
            return new QueryCompileError("Cursor does not match this query's sort order.");
        }

        var parameters = new List<(string Name, object? Value)>(keys.Count);
        var bound = new object?[keys.Count];
        var index = 0;
        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.True or JsonValueKind.False
                || !IsFiniteOrNonNumeric(item))
            {
                return new QueryCompileError("Cursor is invalid.");
            }
            bound[index] = ToSqliteScalar(item);
            if (bound[index] is { } value)
            {
                parameters.Add(($"@_c{index}", value));
            }
            index++;
        }

        var sql = KeysetAfter(keys, bound, keys.Count - 1);
        for (var i = keys.Count - 2; i >= 0; i--)
        {
            sql = $"({KeysetAfter(keys, bound, i)} OR ({KeysetEqual(keys, bound, i)} AND {sql}))";
        }
        return new CursorPredicate(sql, parameters);
    }

    private static string KeysetAfter(IReadOnlyList<SortKey> keys, object?[] bound, int i)
    {
        var key = keys[i];
        var isNull = bound[i] is null;
        if (key.Descending)
        {
            return isNull ? "0" : NeverNull(key) ? $"{key.Sql} < @_c{i}" : $"({key.Sql} < @_c{i} OR {key.Sql} IS NULL)";
        }
        return isNull ? $"{key.Sql} IS NOT NULL" : $"{key.Sql} > @_c{i}";
    }

    private static bool NeverNull(SortKey key) => key.Field is "id" or "createdAt" or "updatedAt";

    private static string KeysetEqual(IReadOnlyList<SortKey> keys, object?[] bound, int i) =>
        bound[i] is null ? $"{keys[i].Sql} IS NULL" : $"{keys[i].Sql} = @_c{i}";

    internal static string SortFingerprint(IReadOnlyList<SortKey> keys)
    {
        if (keys.Count == 1)
        {
            return string.Concat(keys[0].Field, keys[0].Descending ? ":d;" : ":a;");
        }
        if (keys.Count == 2)
        {
            return string.Concat(
                keys[0].Field,
                keys[0].Descending ? ":d;" : ":a;",
                keys[1].Field,
                keys[1].Descending ? ":d;" : ":a;");
        }

        var sb = new StringBuilder();
        for (var i = 0; i < keys.Count; i++)
        {
            sb.Append(keys[i].Field).Append(keys[i].Descending ? ":d;" : ":a;");
        }
        return sb.ToString();
    }
}
