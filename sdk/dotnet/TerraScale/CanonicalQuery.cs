using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TerraScale;

internal static class CanonicalQuery
{
    public const int MaxGetQueryLength = 2048;

    private const int DefaultQueryLimit = 50;

    private const int DefaultSearchLimit = 20;

    private static readonly JsonWriterOptions s_fastWriterOptions = new() { SkipValidation = true };

    public static string CanonicalWhereJson(FilterNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        using var buffer = new PooledBufferWriter();
        using (var writer = new Utf8JsonWriter(buffer, s_fastWriterOptions))
        {
            WriteFilterNode(writer, node);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string? TryBuildQueryGetPath(string documentsPath, QueryRequest request)
    {
        if (request.Computed is { Count: > 0 }
            || !TryEncodeIncludes(request.Include, out var include)
            || !TryEncodeSorts(request.Sort, out var sort)
            || !TryEncodeSelect(request.Select, out var select))
        {
            return null;
        }
        var where = request.Where is { } filter ? CanonicalWhereJson(filter) : null;
        var cursor = request.Cursor is { Length: > 0 } c ? c : null;
        var includeTotal = request.IncludeTotal == false ? "false" : null;
        var limit = request.Limit != DefaultQueryLimit ? request.Limit.ToString(CultureInfo.InvariantCulture) : null;
        var offset = request.Offset != 0 ? request.Offset.ToString(CultureInfo.InvariantCulture) : null;
        var path = SdkPath.WithQuery(
            documentsPath,
            ("cursor", cursor),
            ("include", include),
            ("includeTotal", includeTotal),
            ("limit", limit),
            ("offset", offset),
            ("select", select),
            ("sort", sort),
            ("where", where));
        return QueryLength(path, documentsPath) <= MaxGetQueryLength ? path : null;
    }

    public static string? TryBuildListGetPath(string documentsPath, ListDocumentsOptions? options)
    {
        if (options is null)
        {
            return documentsPath;
        }
        ValidateListOptions(options);
        if (!TryEncodeNames(options.Include, out var include)
            || !TryEncodeSorts(options.Sort, out var sort)
            || !TryEncodeSelect(options.Select, out var select))
        {
            return null;
        }
        var where = options.Where is { } filter ? CanonicalWhereJson(filter) : null;
        var cursor = options.Cursor is { Length: > 0 } c ? c : null;
        var includeTotal = options.IncludeTotal == false ? "false" : null;
        var limit = options.Limit is { } l && l != DefaultQueryLimit ? l.ToString(CultureInfo.InvariantCulture) : null;
        var offset = options.Offset is { } o && o != 0 ? o.ToString(CultureInfo.InvariantCulture) : null;
        var path = SdkPath.WithQuery(
            documentsPath,
            ("cursor", cursor),
            ("include", include),
            ("includeTotal", includeTotal),
            ("limit", limit),
            ("offset", offset),
            ("select", select),
            ("sort", sort),
            ("where", where));
        return QueryLength(path, documentsPath) <= MaxGetQueryLength ? path : null;
    }

    public static QueryRequest ToQueryRequest(ListDocumentsOptions options)
    {
        IncludeSpec[]? includes = null;
        if (options.Include is { Count: > 0 } names)
        {
            includes = new IncludeSpec[names.Count];
            for (var i = 0; i < names.Count; i++)
            {
                includes[i] = new IncludeSpec(names[i]);
            }
        }
        return new QueryRequest(
            options.Where,
            options.Sort,
            includes,
            options.Select,
            options.Limit ?? DefaultQueryLimit,
            options.Offset ?? 0)
        {
            Cursor = options.Cursor is { Length: > 0 } cursor ? cursor : null,
            IncludeTotal = options.IncludeTotal,
        };
    }

    public static string? TryBuildSearchGetPath(string searchPath, SearchRequest request)
    {
        ValidateSearchRequest(request);
        if (request.Vector is not null
            || !TryEncodeIncludes(request.Include, out var include)
            || !TryEncodeSelect(request.Select, out var select))
        {
            return null;
        }
        var where = request.Where is { } filter ? CanonicalWhereJson(filter) : null;
        var includeTotal = !request.IncludeTotal ? "false" : null;
        var limit = request.Limit != DefaultSearchLimit ? request.Limit.ToString(CultureInfo.InvariantCulture) : null;
        var offset = request.Offset != 0 ? request.Offset.ToString(CultureInfo.InvariantCulture) : null;
        var path = SdkPath.WithQuery(
            searchPath,
            ("idsOnly", request.IdsOnly is true ? "true" : null),
            ("include", include),
            ("includeTotal", includeTotal),
            ("languages", request.Languages is { Count: > 0 } languages ? string.Join(',', languages.Select(LanguageCode)) : null),
            ("limit", limit),
            ("match", request.Match is SearchMatch.Any ? "any" : null),
            ("offset", offset),
            ("q", request.Query),
            ("scores", request.Scores is true ? "true" : null),
            ("select", select),
            ("where", where));
        return QueryLength(path, searchPath) <= MaxGetQueryLength ? path : null;
    }

    private static string LanguageCode(SearchLanguage language) => language switch
    {
        SearchLanguage.Pt => "pt",
        SearchLanguage.En => "en",
        _ => throw new ArgumentOutOfRangeException(nameof(language)),
    };

    public static string? TryBuildCountGetPath(string countPath, FilterNode? where)
    {
        if (where is null)
        {
            return countPath;
        }
        var path = SdkPath.WithQuery(countPath, ("where", CanonicalWhereJson(where)));
        return QueryLength(path, countPath) <= MaxGetQueryLength ? path : null;
    }

    public static void ValidateSearchRequest(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Limit, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegative(request.Offset, nameof(request));
    }

    public static void ValidateVectorSearchRequest(VectorSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Field, nameof(request));
        ArgumentNullException.ThrowIfNull(request.Vector, nameof(request));
        ArgumentOutOfRangeException.ThrowIfZero(request.Vector.Count, nameof(request));
        for (var i = 0; i < request.Vector.Count; i++)
        {
            if (!float.IsFinite(request.Vector[i]))
            {
                throw new ArgumentOutOfRangeException(nameof(request), "Vector components must be finite numbers.");
            }
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Limit, nameof(request));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Limit, VectorSearchRequest.MaxLimit, nameof(request));
    }

    private static void ValidateListOptions(ListDocumentsOptions options)
    {
        if (options.Limit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(options));
        }
        if (options.Offset is { } offset)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset, nameof(options));
        }
        if (options.Sort is { Count: > 0 } sort)
        {
            for (var i = 0; i < sort.Count; i++)
            {
                ArgumentNullException.ThrowIfNull(sort[i], nameof(options));
                if (sort[i].Expr is null)
                {
                    ArgumentException.ThrowIfNullOrEmpty(sort[i].Field, nameof(options));
                }
            }
        }
        if (options.Include is { Count: > 0 } include)
        {
            for (var i = 0; i < include.Count; i++)
            {
                ArgumentException.ThrowIfNullOrEmpty(include[i], nameof(options));
            }
        }
        if (options.Select is { Count: > 0 } select)
        {
            for (var i = 0; i < select.Count; i++)
            {
                ArgumentException.ThrowIfNullOrEmpty(select[i], nameof(options));
            }
        }
    }

    private static int QueryLength(string fullPath, string basePath) =>
        fullPath.Length > basePath.Length ? fullPath.Length - basePath.Length - 1 : 0;

    private static bool IsSimpleToken(string? value) =>
        value is { Length: > 0 } && !char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1]) && !value.Contains(',');

    private static bool TryEncodeIncludes(IReadOnlyList<IncludeSpec>? includes, out string? encoded)
    {
        if (includes is not { Count: > 0 })
        {
            encoded = null;
            return true;
        }
        if (includes.Count == 1)
        {
            var single = includes[0];
            if (single is null
                || single.As is not null
                || single.Where is not null
                || single.Sort is { Count: > 0 }
                || single.Limit is not null
                || single.Include is { Count: > 0 }
                || !IsSimpleToken(single.Relation))
            {
                encoded = null;
                return false;
            }
            encoded = single.Relation;
            return true;
        }
        var names = new string[includes.Count];
        for (var i = 0; i < includes.Count; i++)
        {
            var spec = includes[i];
            if (spec is null
                || spec.As is not null
                || spec.Where is not null
                || spec.Sort is { Count: > 0 }
                || spec.Limit is not null
                || spec.Include is { Count: > 0 }
                || !IsSimpleToken(spec.Relation))
            {
                encoded = null;
                return false;
            }
            names[i] = spec.Relation;
        }
        encoded = string.Join(',', names);
        return true;
    }

    private static bool TryEncodeNames(IReadOnlyList<string>? names, out string? encoded)
    {
        if (names is not { Count: > 0 })
        {
            encoded = null;
            return true;
        }
        if (names.Count == 1)
        {
            if (!IsSimpleToken(names[0]))
            {
                encoded = null;
                return false;
            }
            encoded = names[0];
            return true;
        }
        var items = new string[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            if (!IsSimpleToken(names[i]))
            {
                encoded = null;
                return false;
            }
            items[i] = names[i];
        }
        encoded = string.Join(',', items);
        return true;
    }

    private static bool TryEncodeSorts(IReadOnlyList<SortSpec>? sorts, out string? encoded)
    {
        if (sorts is not { Count: > 0 })
        {
            encoded = null;
            return true;
        }
        if (sorts.Count == 1)
        {
            var single = sorts[0];
            if (single is null || single.Expr is not null || !IsSimpleToken(single.Field) || single.Field[0] is '-' or '+')
            {
                encoded = null;
                return false;
            }
            encoded = single.Direction == SortDirection.Desc ? string.Concat("-", single.Field) : single.Field;
            return true;
        }
        var entries = new string[sorts.Count];
        for (var i = 0; i < sorts.Count; i++)
        {
            var spec = sorts[i];
            if (spec is null || spec.Expr is not null || !IsSimpleToken(spec.Field) || spec.Field[0] is '-' or '+')
            {
                encoded = null;
                return false;
            }
            entries[i] = spec.Direction == SortDirection.Desc ? string.Concat("-", spec.Field) : spec.Field;
        }
        encoded = string.Join(',', entries);
        return true;
    }

    private static bool TryEncodeSelect(IReadOnlyList<string>? select, out string? encoded) =>
        TryEncodeNames(select, out encoded);

    private static void WriteFilterNode(Utf8JsonWriter writer, FilterNode node)
    {
        writer.WriteStartObject();
        if (node.Args is { } args)
        {
            writer.WriteStartArray("args"u8);
            for (var i = 0; i < args.Count; i++)
            {
                WriteCanonicalExpr(writer, args[i]);
            }
            writer.WriteEndArray();
        }
        if (node.Children is { } children)
        {
            writer.WriteStartArray("children"u8);
            for (var i = 0; i < children.Count; i++)
            {
                WriteFilterNode(writer, children[i]);
            }
            writer.WriteEndArray();
        }
        if (node.Field is { } field)
        {
            writer.WriteString("field"u8, field);
        }
        if (node.Fields is { } fields)
        {
            writer.WriteStartArray("fields"u8);
            for (var i = 0; i < fields.Count; i++)
            {
                writer.WriteStringValue(fields[i]);
            }
            writer.WriteEndArray();
        }
        writer.WriteString("op"u8, OperatorName(node.Op));
        if (node.RelationFilter is { } relationFilter)
        {
            writer.WritePropertyName("relationFilter"u8);
            WriteFilterNode(writer, relationFilter);
        }
        if (node.RelationName is { } relationName)
        {
            writer.WriteString("relationName"u8, relationName);
        }
        if (node.Value is { } value)
        {
            writer.WritePropertyName("value"u8);
            WriteCanonicalFilterValue(writer, value);
        }
        writer.WriteEndObject();
    }

    private static void WriteCanonicalExpr(Utf8JsonWriter writer, ExprNode node)
    {
        switch (node.Kind)
        {
            case ExprKind.Field:
                writer.WriteStartObject();
                writer.WriteString("field"u8, node.Field);
                writer.WriteEndObject();
                break;
            case ExprKind.Value:
                writer.WriteStartObject();
                if (node.Type is { } type)
                {
                    writer.WriteString("type"u8, ExprNodeJsonConverter.TypeName(type));
                }
                writer.WritePropertyName("value"u8);
                WriteCanonicalFilterValue(writer, node.Value ?? FilterValue.Null);
                writer.WriteEndObject();
                break;
            case ExprKind.Call:
                writer.WriteStartObject();
                writer.WriteStartArray("args"u8);
                foreach (var arg in node.Args ?? [])
                {
                    WriteCanonicalExpr(writer, arg);
                }
                writer.WriteEndArray();
                writer.WriteString("op"u8, ExprNodeJsonConverter.FunctionName(node.Function ?? ExprFunction.Add));
                writer.WriteEndObject();
                break;
            case ExprKind.Condition:
                WriteFilterNode(writer, node.Condition!);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(node), node.Kind, "Unknown expression kind.");
        }
    }

    private static void WriteCanonicalFilterValue(Utf8JsonWriter writer, FilterValue value)
    {
        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            WriteCanonicalElement(writer, value.Element);
            return;
        }
        value.WriteTo(writer);
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                writer.WriteStartObject();
                var properties = new List<JsonProperty>();
                foreach (var property in element.EnumerateObject())
                {
                    properties.Add(property);
                }
                properties.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
                for (var i = 0; i < properties.Count; i++)
                {
                    writer.WritePropertyName(properties[i].Name);
                    WriteCanonicalElement(writer, properties[i].Value);
                }
                writer.WriteEndObject();
                break;
            }
            case JsonValueKind.Array:
            {
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalElement(writer, item);
                }
                writer.WriteEndArray();
                break;
            }
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static ReadOnlySpan<byte> OperatorName(FilterOperator op) => op switch
    {
        FilterOperator.Eq => "Eq"u8,
        FilterOperator.Neq => "Neq"u8,
        FilterOperator.Gt => "Gt"u8,
        FilterOperator.Gte => "Gte"u8,
        FilterOperator.Lt => "Lt"u8,
        FilterOperator.Lte => "Lte"u8,
        FilterOperator.In => "In"u8,
        FilterOperator.Contains => "Contains"u8,
        FilterOperator.StartsWith => "StartsWith"u8,
        FilterOperator.EndsWith => "EndsWith"u8,
        FilterOperator.IsNull => "IsNull"u8,
        FilterOperator.And => "And"u8,
        FilterOperator.Or => "Or"u8,
        FilterOperator.Not => "Not"u8,
        FilterOperator.Relation => "Relation"u8,
        FilterOperator.NotIn => "NotIn"u8,
        FilterOperator.IContains => "IContains"u8,
        FilterOperator.ArrayContains => "ArrayContains"u8,
        FilterOperator.Exists => "Exists"u8,
        FilterOperator.Between => "Between"u8,
        FilterOperator.IsEmpty => "IsEmpty"u8,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unknown filter operator."),
    };
}
