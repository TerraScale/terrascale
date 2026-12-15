using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Live;

public sealed record LivePlannedQuery(string Alias, LiveQuerySpec Spec, LiveResumeState? Resume);

public sealed record LivePlan(IReadOnlyList<LivePlannedQuery> Queries, long? MaxEventBytes = null, bool Snapshots = false);

public readonly union LivePlanOutcome(LivePlan, ApiBadRequest);

public readonly union LiveBodyOutcome(LiveRequestBody, ApiBadRequest);

public readonly union LiveSearchOutcome(SearchRequest, ApiBadRequest);

public static class LiveRequestParser
{
    public const string ValidationCode = "validation_error";

    public const int MaxAliasLength = 64;

    public const int MaxSpecBytes = 16_384;

    public const int MaxPlannedMaterializedRows = 50_000;

    public const int MaxEncodedRequestLength = 65_536;

    private static readonly AggregateMetric[] DefaultMetrics = [new("count", AggregateFunction.Count)];

    public static bool IsValidAlias(string? alias)
    {
        if (alias is not { Length: > 0 and <= MaxAliasLength })
        {
            return false;
        }

        foreach (var ch in alias)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static async ValueTask<LiveBodyOutcome> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var body = await JsonSerializer.DeserializeAsync<LiveRequestBody>(request.Body, ServerJson.Options, cancellationToken);
            return body is null ? Invalid("Request body must be a JSON object with a 'queries' map.") : body;
        }
        catch (JsonException exception)
        {
            return Invalid($"Request body is not a valid live request: {exception.Message}");
        }
    }

    public static bool UsesQueryString(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.ContainsKey("q") || query.ContainsKey("collection");
    }

    public static LivePlanOutcome FromQueryString(IQueryCollection query, string? routeCollection, LiveConfig config)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(config);
        if (Single(query, "q") is { } encoded)
        {
            return encoded.Length > MaxEncodedRequestLength
                ? Invalid($"q may be at most {MaxEncodedRequestLength} characters.")
                : DecodeRequest(encoded) switch
                {
                    LiveRequestBody body => Plan(body, config),
                    ApiBadRequest invalid => invalid,
                };
        }

        var collection = routeCollection is { Length: > 0 } ? routeCollection : Single(query, "collection");
        if (collection is not { Length: > 0 })
        {
            return Invalid("collection is required, or pass q=<URL-encoded live request JSON>.");
        }

        var alias = Single(query, "alias") ?? DefaultAlias(Single(query, "signal"), collection);
        return BuildQuery(query, collection) switch
        {
            LiveQueryBody body => Plan(new LiveRequestBody(new Dictionary<string, LiveQueryBody?>(StringComparer.Ordinal) { [alias] = body }), config),
            ApiBadRequest invalid => invalid,
        };
    }

    public static LivePlanOutcome Plan(LiveRequestBody body, LiveConfig config)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(config);
        if (body.Queries is not { Count: > 0 } queries)
        {
            return Invalid("queries must contain at least one live query.");
        }

        if (queries.Count > config.MaxQueriesPerStream)
        {
            return Invalid($"A live stream may subscribe to at most {config.MaxQueriesPerStream} queries.");
        }

        if (RealtimeEndpointSupport.ValidateMaxEventBytes(body.MaxEventBytes) is ApiBadRequest rejected)
        {
            return rejected;
        }

        var planned = new List<LivePlannedQuery>(queries.Count);
        foreach (var (alias, query) in queries)
        {
            if (!IsValidAlias(alias))
            {
                return Invalid($"Query alias '{alias}' must be 1-{MaxAliasLength} characters of letters, digits, '_' or '-'.");
            }

            if (AddSpec(planned, alias, query, config) is { } failure)
            {
                return failure;
            }
        }

        if (body.Snapshots && body.Resume is { Count: > 0 })
        {
            return Invalid("resume is not supported with snapshots; reconnect without resume to receive full results.");
        }

        return body.Snapshots
            ? new LivePlan(planned, body.MaxEventBytes, Snapshots: true)
            : AttachResume(planned, body.Resume, body.MaxEventBytes, config);
    }

    private readonly union SpecOutcome(LiveQuerySpec, ApiBadRequest);

    private readonly union QueryBodyOutcome(LiveQueryBody, ApiBadRequest);

    private static LivePlanOutcome AttachResume(List<LivePlannedQuery> planned, IReadOnlyDictionary<string, LiveResumeBody?>? resume, long? maxEventBytes, LiveConfig config)
    {
        if (resume is null || resume.Count == 0)
        {
            return new LivePlan(planned, maxEventBytes);
        }

        var byAlias = new Dictionary<string, int>(planned.Count, StringComparer.Ordinal);
        for (var i = 0; i < planned.Count; i++)
        {
            byAlias[planned[i].Alias] = i;
        }

        foreach (var (alias, state) in resume)
        {
            if (!byAlias.TryGetValue(alias, out var index))
            {
                return Invalid($"Resume entry '{alias}' does not match a query alias.");
            }

            if (state is null)
            {
                continue;
            }

            if (state.Rows is { } rows && rows.Count > config.MaxRowsPerQuery)
            {
                return Invalid($"Resume entry '{alias}' lists more than {config.MaxRowsPerQuery} rows.");
            }

            planned[index] = planned[index] with { Resume = new LiveResumeState(state.Digest, state.Rows) };
        }

        return new LivePlan(planned, maxEventBytes);
    }

    private static SpecOutcome BuildSpec(string alias, LiveQueryBody? query, LiveConfig config)
    {
        if (query is null)
        {
            return Invalid($"Query '{alias}' must be an object.");
        }

        if (!Identifiers.IsValidName(query.Collection))
        {
            return Invalid($"Query '{alias}' must name a valid collection.");
        }

        if (query.Offset is > 0)
        {
            return Invalid($"Query '{alias}': live queries do not support offset pagination.");
        }

        if (!string.IsNullOrEmpty(query.Cursor))
        {
            return Invalid($"Query '{alias}': live queries do not support cursor pagination.");
        }

        if (query.Limit is { } limit && (limit <= 0 || limit > config.MaxRowsPerQuery))
        {
            return Invalid($"Query '{alias}': limit must be between 1 and {config.MaxRowsPerQuery}.");
        }

        var hasSearch = query.Search is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
        var modes = (query.Id is null ? 0 : 1) + (query.Aggregate is null ? 0 : 1) + (hasSearch ? 1 : 0);
        if (modes > 1)
        {
            return Invalid($"Query '{alias}' may set only one of id, aggregate or search.");
        }

        var collection = query.Collection!;
        var total = query.Total ?? query.IncludeTotal ?? false;
        if (query.Id is { } id)
        {
            return Identifiers.IsValidDocumentId(id)
                ? (SpecOutcome)new LiveQuerySpec(collection, DocumentId: id, Include: query.Include, Select: query.Select)
                : Invalid($"Query '{alias}': document id '{id}' is invalid.");
        }

        if (query.Aggregate is { } aggregate)
        {
            if (aggregate.Where is not null && query.Where is not null)
            {
                return Invalid($"Query '{alias}': set where either on the query or inside aggregate, not both.");
            }

            return new LiveQuerySpec(collection, Aggregate: aggregate with
            {
                Where = aggregate.Where ?? query.Where,
                Metrics = aggregate.Metrics is { Count: > 0 } metrics ? metrics : DefaultMetrics,
            });
        }

        if (hasSearch)
        {
            return ParseSearch(alias, query, query.Search!.Value, total, config) switch
            {
                SearchRequest search => new LiveQuerySpec(collection, Search: search, IncludeTotal: total),
                ApiBadRequest invalid => invalid,
            };
        }

        var request = new QueryRequest(
            query.Where,
            query.Sort,
            query.Include,
            query.Select,
            query.Limit ?? Math.Min(LiveConfig.DefaultQueryLimit, config.MaxRowsPerQuery),
            0,
            null,
            total);
        return new LiveQuerySpec(collection, Query: request, IncludeTotal: total);
    }

    private static LiveSearchOutcome ParseSearch(string alias, LiveQueryBody query, JsonElement element, bool total, LiveConfig config)
    {
        SearchRequest? parsed;
        if (element.ValueKind == JsonValueKind.String)
        {
            parsed = new SearchRequest(element.GetString() ?? string.Empty);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            try
            {
                parsed = element.Deserialize<SearchRequest>(ServerJson.Options);
            }
            catch (JsonException exception)
            {
                return Invalid($"Query '{alias}': search is not valid: {exception.Message}");
            }
        }
        else
        {
            return Invalid($"Query '{alias}': search must be a string or an object with a 'query' field.");
        }

        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Query))
        {
            return Invalid($"Query '{alias}': search requires non-empty query text.");
        }

        if (parsed.Offset > 0)
        {
            return Invalid($"Query '{alias}': live search does not support offset pagination.");
        }

        if (parsed.Where is not null && query.Where is not null)
        {
            return Invalid($"Query '{alias}': set where either on the query or inside search, not both.");
        }

        var limit = query.Limit ?? parsed.Limit;
        if (limit <= 0 || limit > config.MaxRowsPerQuery)
        {
            return Invalid($"Query '{alias}': limit must be between 1 and {config.MaxRowsPerQuery}.");
        }

        return parsed with
        {
            Limit = limit,
            Offset = 0,
            Where = parsed.Where ?? query.Where,
            Include = parsed.Include ?? query.Include,
            Select = parsed.Select ?? query.Select,
            IncludeTotal = total,
        };
    }

    private static LiveBodyOutcome DecodeRequest(string encoded)
    {
        try
        {
            var body = JsonSerializer.Deserialize<LiveRequestBody>(encoded, ServerJson.Options);
            return body is null ? Invalid("q must be a JSON live request object.") : body;
        }
        catch (JsonException exception)
        {
            return Invalid($"q is not a valid live request: {exception.Message}");
        }
    }

    private static QueryBodyOutcome BuildQuery(IQueryCollection query, string collection) =>
        DocumentQueryStringParser.ParseQuery(query) switch
        {
            DocumentQueryInvalid failed => Invalid(failed.Message),
            QueryRequest request => SelectMode(query, BaseBody(query, collection, request)),
        };

    private static LiveQueryBody BaseBody(IQueryCollection query, string collection, QueryRequest request)
    {
        var total = Single(query, "total") ?? Single(query, "includeTotal");
        bool? includeTotal = total is null ? null : bool.TryParse(total, out var flag) && flag;
        return new LiveQueryBody(
            collection,
            request.Where,
            request.Sort,
            request.Include,
            request.Select,
            query.ContainsKey("limit") ? request.Limit : null,
            request.Offset,
            request.Cursor,
            includeTotal);
    }

    private static QueryBodyOutcome SelectMode(IQueryCollection query, LiveQueryBody body)
    {
        var id = Single(query, "id");
        var search = Single(query, "search");
        var mode = Single(query, "mode")?.ToLowerInvariant() ?? (id is not null ? "document" : search is not null ? "search" : "list");
        return mode switch
        {
            "list" => body,
            "document" when id is not null => body with { Id = id, Sort = null, Limit = null, Total = null },
            "document" => Invalid("mode=document requires id=<documentId>."),
            "aggregate" => AggregateBody(query, body),
            "search" when search is not null => body with { Search = JsonSerializer.SerializeToElement(search, ServerJson.Options) },
            "search" => Invalid("mode=search requires search=<text>."),
            _ => Invalid($"mode '{mode}' is not supported; use list, document, aggregate or search."),
        };
    }

    private static QueryBodyOutcome AggregateBody(IQueryCollection query, LiveQueryBody body)
    {
        IReadOnlyList<string>? groupBy = Single(query, "groupBy") is { } raw
            ? raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;
        IReadOnlyList<AggregateMetric> metrics = DefaultMetrics;
        if (Single(query, "metrics") is { } encoded)
        {
            try
            {
                metrics = JsonSerializer.Deserialize<AggregateMetric[]>(encoded, ServerJson.Options) ?? DefaultMetrics;
            }
            catch (JsonException exception)
            {
                return Invalid($"metrics is not a valid aggregate metric list: {exception.Message}");
            }
        }

        return body with
        {
            Aggregate = new AggregateRequest(null, groupBy, metrics),
            Sort = null,
            Limit = null,
            Total = null,
        };
    }

    private static ApiBadRequest? AddSpec(List<LivePlannedQuery> planned, string alias, LiveQueryBody? query, LiveConfig config) =>
        BuildSpec(alias, query, config) switch
        {
            LiveQuerySpec spec => ValidateBudget(alias, spec, config) ?? Added(planned, new LivePlannedQuery(alias, spec, null)),
            ApiBadRequest invalid => invalid,
        };

    private static ApiBadRequest? ValidateBudget(string alias, LiveQuerySpec spec, LiveConfig config)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(spec, ServerJson.Options).Length > MaxSpecBytes)
        {
            return Invalid($"Query '{alias}' exceeds the {MaxSpecBytes}-byte specification limit.");
        }

        var includes = spec.Query?.Include ?? spec.Search?.Include ?? spec.Include;
        if (includes is not { Count: > 0 })
        {
            return null;
        }

        long baseRows = spec.DocumentId is not null ? 1 : (spec.Query?.Limit ?? spec.Search?.Limit ?? 1);
        var estimated = EstimateMaterializedRows(baseRows, includes, config.Limits, 0);
        return estimated > MaxPlannedMaterializedRows
            ? Invalid($"Query '{alias}' include fan-out exceeds the {MaxPlannedMaterializedRows}-row materialization limit; reduce limit or include depth.")
            : null;
    }

    private static long EstimateMaterializedRows(long parentRows, IReadOnlyList<IncludeSpec> includes, LiveLimits limits, int depth)
    {
        if (depth >= limits.MaxIncludeDepth || includes.Count == 0)
        {
            return parentRows;
        }

        var total = parentRows;
        for (var i = 0; i < includes.Count; i++)
        {
            var include = includes[i];
            long perParent = include.Limit is { } cap && cap > 0 ? Math.Min(cap, limits.MaxIncludePerParent) : limits.MaxIncludePerParent;
            var children = parentRows > MaxPlannedMaterializedRows / Math.Max(1, perParent)
                ? MaxPlannedMaterializedRows + 1L
                : parentRows * perParent;
            var nested = include.Include is { Count: > 0 } sub
                ? EstimateMaterializedRows(children, sub, limits, depth + 1)
                : children;
            total = total > MaxPlannedMaterializedRows - nested ? MaxPlannedMaterializedRows + 1L : total + nested;
            if (total > MaxPlannedMaterializedRows)
            {
                return total;
            }
        }

        return total;
    }

    private static ApiBadRequest? Added(List<LivePlannedQuery> planned, LivePlannedQuery query)
    {
        planned.Add(query);
        return null;
    }

    private static string DefaultAlias(string? signal, string collection)
    {
        var trimmed = signal?.TrimStart('_');
        return IsValidAlias(trimmed) ? trimmed! : collection;
    }

    private static string? Single(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var values) && !StringValues.IsNullOrEmpty(values) ? values[^1] : null;

    private static ApiBadRequest Invalid(string message) => new(message, ValidationCode);
}
