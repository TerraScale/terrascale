using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed partial class AppDocumentStore
{
    public const int MaxSearchChars = 512;
    public const int MaxGroupFields = 3;
    public const int MaxMetrics = 8;

    private static readonly HostingError InvalidSearch = HostingError.Invalid(
        "Use a search of 1 to 512 characters with up to 32 words in a collection with searchable text fields.");
    private static readonly HostingError InvalidComputed = HostingError.Invalid(
        "Count and aggregate queries take no id, sort, cursor or offset. Search takes 1 to 512 characters and no sort or cursor. Aggregates take up to 3 group fields and 8 uniquely named count, sum, avg, min or max metrics.");
    private static readonly HostingError InvalidCount = HostingError.Invalid("Invalid document count.");
    private static readonly HostingError InvalidAggregate = HostingError.Invalid(
        "Use up to 3 group fields and 8 metrics over known fields, with at most 10,000 groups. Narrow the filter or group by fewer fields.");

    private static readonly FrozenDictionary<string, AggregateFunction> Functions = new Dictionary<string, AggregateFunction>(StringComparer.Ordinal)
    {
        ["count"] = AggregateFunction.Count,
        ["sum"] = AggregateFunction.Sum,
        ["avg"] = AggregateFunction.Avg,
        ["min"] = AggregateFunction.Min,
        ["max"] = AggregateFunction.Max,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static bool IsComputed(AppQuery query) =>
        query.Count || query.Search is not null || query.GroupBy is not null || query.Metrics is not null;

    private static bool IsAggregate(AppQuery query) => query.GroupBy is not null || query.Metrics is not null;

    private static bool IsValidComputed(AppQuery query)
    {
        if (!IsComputed(query))
        {
            return true;
        }
        if (query.Id is not null || query.Sort is not null || query.Cursor is not null)
        {
            return false;
        }
        var aggregate = IsAggregate(query);
        if (query.Search is { } text && (aggregate || text.Length is 0 or > MaxSearchChars
            || string.IsNullOrWhiteSpace(text) || text.AsSpan().ContainsAnyInRange((char)0, (char)0x1f)))
        {
            return false;
        }
        if (query.Count && (aggregate || query.Offset != 0))
        {
            return false;
        }
        return !aggregate || IsValidAggregate(query);
    }

    private static bool IsValidAggregate(AppQuery query)
    {
        if (query.Offset != 0 || query.GroupBy is { Count: 0 or > MaxGroupFields } || query.Metrics is { Count: 0 or > MaxMetrics })
        {
            return false;
        }
        var outputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in query.GroupBy ?? [])
        {
            if (!Identifiers.IsValidFieldPath(field) || !outputs.Add(field))
            {
                return false;
            }
        }
        foreach (var metric in query.Metrics ?? [])
        {
            if (metric is null || !Identifiers.IsValidName(metric.As) || !outputs.Add(metric.As)
                || !Functions.TryGetValue(metric.Function ?? "", out var function)
                || (metric.Field is null ? function != AggregateFunction.Count : !Identifiers.IsValidFieldPath(metric.Field)))
            {
                return false;
            }
        }
        return true;
    }

    private ValueTask<PageResult> ComputeAsync(string db, AppQuery query, FilterNode? where, CancellationToken ct)
    {
        if (query.Count)
        {
            return query.Search is { } text ? SearchCountAsync(db, query, text, where, ct) : CountAsync(db, query, where, ct);
        }
        return query.Search is { } search ? SearchPageAsync(db, query, search, where, ct) : AggregatePageAsync(db, query, where, ct);
    }

    private PageResult Absent(AppQuery query, long? count = null) =>
        hosting.LinkProjects ? Missing : new AppDocuments(query.Collection, [], false, null, count);

    private async ValueTask<PageResult> CountAsync(string db, AppQuery query, FilterNode? where, CancellationToken ct) =>
        await engine.CountDocumentsAsync(db, query.Collection, where, ct) switch
        {
            long total => new AppDocuments(query.Collection, [], false, null, total),
            CollectionNotFound => Absent(query, 0),
            EngineValidationFailure => InvalidCount,
            StorageFailure => HostingError.Storage(),
        };

    private async ValueTask<PageResult> SearchCountAsync(string db, AppQuery query, string text, FilterNode? where, CancellationToken ct) =>
        await engine.SearchAsync(db, query.Collection, new SearchRequest(text, Limit: 1, Where: where, IncludeTotal: true), ct) switch
        {
            QueryResponse { Total: >= 0 } page => new AppDocuments(query.Collection, [], false, null, page.Total),
            QueryResponse => HostingError.Storage(),
            CollectionNotFound => Absent(query, 0),
            EngineValidationFailure => InvalidSearch,
            StorageFailure => HostingError.Storage(),
        };

    private async ValueTask<PageResult> SearchPageAsync(string db, AppQuery query, string text, FilterNode? where, CancellationToken ct) =>
        await engine.SearchAsync(db, query.Collection,
            new SearchRequest(text, Limit: query.Limit + 1, Offset: query.Offset, Where: where, IncludeTotal: false), ct) switch
        {
            QueryResponse page => Page(query, page.Items, page.Items.Count > query.Limit, null),
            CollectionNotFound => Absent(query),
            EngineValidationFailure => InvalidSearch,
            StorageFailure => HostingError.Storage(),
        };

    private async ValueTask<PageResult> AggregatePageAsync(string db, AppQuery query, FilterNode? where, CancellationToken ct)
    {
        var metrics = query.Metrics?.Select(x => new AggregateMetric(x.As, Functions[x.Function], x.Field)).ToArray();
        var request = new AggregateRequest(where, query.GroupBy?.ToArray(), metrics);
        return await engine.AggregateAsync(db, query.Collection, request, ct) switch
        {
            AggregateResponse response => new AppDocuments(query.Collection, [], response.Rows.Count > query.Limit, null,
                Groups: response.Rows.Take(query.Limit).ToArray()),
            CollectionNotFound => hosting.LinkProjects ? Missing : new AppDocuments(query.Collection, [], false, null, Groups: []),
            EngineValidationFailure => InvalidAggregate,
            StorageFailure => HostingError.Storage(),
        };
    }
}
