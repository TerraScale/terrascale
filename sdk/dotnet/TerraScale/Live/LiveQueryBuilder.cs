using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale;

public sealed class LiveQueryBuilder
{
    private readonly List<SortSpec> _sort = [];
    private readonly List<IncludeSpec> _include = [];
    private readonly List<string> _select = [];
    private FilterNode? _where;
    private int? _limit;
    private bool _total;

    internal LiveQueryBuilder()
    {
    }

    public LiveQueryBuilder Where(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.And, _where, filter);
        return this;
    }

    public LiveQueryBuilder Where(string field, FilterValue value) => Where(Filter.Eq(field, value));

    public LiveQueryBuilder WhereEq(string field, FilterValue value) => Where(Filter.Eq(field, value));

    public LiveQueryBuilder WhereNeq(string field, FilterValue value) => Where(Filter.Neq(field, value));

    public LiveQueryBuilder WhereGt(string field, FilterValue value) => Where(Filter.Gt(field, value));

    public LiveQueryBuilder WhereGte(string field, FilterValue value) => Where(Filter.Gte(field, value));

    public LiveQueryBuilder WhereLt(string field, FilterValue value) => Where(Filter.Lt(field, value));

    public LiveQueryBuilder WhereLte(string field, FilterValue value) => Where(Filter.Lte(field, value));

    public LiveQueryBuilder WhereIn(string field, params ReadOnlySpan<FilterValue> values) => Where(Filter.In(field, values));

    public LiveQueryBuilder WhereContains(string field, string text) => Where(Filter.Contains(field, text));

    public LiveQueryBuilder And(FilterNode filter) => Where(filter);

    public LiveQueryBuilder Or(FilterNode filter)
    {
        _where = Filter.Combine(FilterOperator.Or, _where, filter);
        return this;
    }

    public LiveQueryBuilder Not(FilterNode filter) => Where(Filter.Not(filter));

    public LiveQueryBuilder WhereRelation(string relation, FilterNode? filter = null) => Where(Filter.Relation(relation, filter));

    public LiveQueryBuilder SortBy(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        _sort.Add(new SortSpec(field));
        return this;
    }

    public LiveQueryBuilder SortByDesc(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        _sort.Add(new SortSpec(field, SortDirection.Desc));
        return this;
    }

    public LiveQueryBuilder Include(string relation, Func<IncludeBuilder, IncludeBuilder>? configure = null)
    {
        _include.Add(IncludeBuilder.Build(relation, configure));
        return this;
    }

    public LiveQueryBuilder Select(params ReadOnlySpan<string> fields)
    {
        foreach (var field in fields)
        {
            ArgumentException.ThrowIfNullOrEmpty(field);
            _select.Add(field);
        }
        return this;
    }

    public LiveQueryBuilder Limit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _limit = limit;
        return this;
    }

    public LiveQueryBuilder Total(bool total = true)
    {
        _total = total;
        return this;
    }

    internal JsonObject ToSpec(string collection)
    {
        var spec = LiveSpecs.Base(collection);
        LiveSpecs.AddWhere(spec, _where);
        LiveSpecs.AddSort(spec, _sort);
        LiveSpecs.AddIncludes(spec, _include);
        LiveSpecs.AddNames(spec, "select", _select);
        if (_limit is { } limit)
        {
            spec["limit"] = limit;
        }
        spec["total"] = _total;
        return spec;
    }
}

internal static class LiveSpecs
{
    public static JsonObject Rows(string collection, Func<LiveQueryBuilder, LiveQueryBuilder>? configure)
    {
        var builder = new LiveQueryBuilder();
        return (configure is { } apply ? apply(builder) : builder).ToSpec(collection);
    }

    public static JsonObject Rows(string collection, QueryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Offset > 0)
        {
            throw new NotSupportedException(
                $"Live queries do not support Offset({request.Offset}). Remove Offset(...) before watching, or read pages with RunAsync or StreamPagesAsync.");
        }
        if (request.Cursor is { Length: > 0 })
        {
            throw new NotSupportedException(
                "Live queries do not support After(cursor). Remove After(...) before watching, or read pages with RunAsync or StreamPagesAsync.");
        }
        if (request.Computed is { Count: > 0 })
        {
            throw new NotSupportedException(
                "Live queries do not support computed select entries. Select stored fields before watching, or read pages with RunAsync or StreamPagesAsync.");
        }
        var spec = Base(collection);
        AddWhere(spec, request.Where);
        AddSort(spec, request.Sort ?? []);
        AddIncludes(spec, request.Include ?? []);
        AddNames(spec, "select", request.Select ?? []);
        spec["limit"] = request.Limit;
        spec["total"] = request.IncludeTotal ?? false;
        return spec;
    }

    public static JsonObject Document(string collection, string id, IEnumerable<string>? include, IEnumerable<string>? select)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        var spec = Base(collection);
        spec["id"] = id;
        AddIncludes(spec, include?.Select(static relation => IncludeBuilder.Build(relation, null)).ToArray() ?? []);
        AddNames(spec, "select", select?.ToArray() ?? []);
        return spec;
    }

    public static JsonObject Search(string collection, SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query, nameof(request));
        var spec = Base(collection);
        spec["total"] = request.IncludeTotal;
        spec["search"] = JsonSerializer.SerializeToNode(request, SdkWireJsonContext.Default.SearchRequest);
        return spec;
    }

    public static JsonObject Aggregate(string collection, AggregateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var spec = Base(collection);
        spec["aggregate"] = JsonSerializer.SerializeToNode(request, SdkWireJsonContext.Default.AggregateRequest);
        return spec;
    }

    public static JsonObject Base(string collection)
    {
        ArgumentException.ThrowIfNullOrEmpty(collection);
        return new JsonObject { ["collection"] = collection };
    }

    public static void AddWhere(JsonObject spec, FilterNode? where)
    {
        if (where is not null)
        {
            spec["where"] = JsonSerializer.SerializeToNode(where, SdkWireJsonContext.Default.FilterNode);
        }
    }

    public static void AddSort(JsonObject spec, IReadOnlyList<SortSpec> sort)
    {
        if (sort.Count == 0)
        {
            return;
        }
        var array = new JsonArray();
        foreach (var item in sort)
        {
            array.Add(item.Expr is not null
                ? JsonSerializer.SerializeToNode(item, SdkWireJsonContext.Default.SortSpec)
                : JsonValue.Create(item.Direction == SortDirection.Desc ? $"-{item.Field}" : item.Field));
        }
        spec["sort"] = array;
    }

    public static void AddIncludes(JsonObject spec, IReadOnlyList<IncludeSpec> includes)
    {
        if (includes.Count == 0)
        {
            return;
        }
        var array = new JsonArray();
        foreach (var include in includes)
        {
            array.Add(IsShorthand(include)
                ? JsonValue.Create(include.Relation)
                : JsonSerializer.SerializeToNode(include, SdkWireJsonContext.Default.IncludeSpec));
        }
        spec["include"] = array;
    }

    public static void AddNames(JsonObject spec, string property, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
        {
            return;
        }
        var array = new JsonArray();
        foreach (var name in names)
        {
            ArgumentException.ThrowIfNullOrEmpty(name, nameof(names));
            array.Add((JsonNode?)JsonValue.Create(name));
        }
        spec[property] = array;
    }

    private static bool IsShorthand(IncludeSpec include) =>
        include is { As: null, Where: null, Sort: null, Limit: null, Include: null };
}
