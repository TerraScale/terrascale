using System.Globalization;
using System.Text.Json;

namespace TerraScale.Sdk;

public sealed partial class CollectionClient
{
    internal const string CountAlias = "count";

    public Task<QueryDocumentsOutcome> ListAsync(ListDocumentsOptions? options = null, CancellationToken cancellationToken = default) =>
        Transport.GetAsync<QueryResponse, QueryDocumentsOutcome>(
            ListPath(options),
            SdkWireJsonContext.Default.QueryResponse,
            static body => body,
            cancellationToken);

    public Task<CountDocumentsOutcome> CountAsync(FilterNode? where = null, CancellationToken cancellationToken = default) =>
        Transport.SendBodyAsync<AggregateRequest, AggregateResponse, CountDocumentsOutcome>(
            HttpMethod.Post,
            $"{Path}/aggregate",
            new AggregateRequest(where, null, [new AggregateMetric(CountAlias, AggregateFunction.Count)]),
            SdkWireJsonContext.Default.AggregateRequest,
            SdkWireJsonContext.Default.AggregateResponse,
            ReadCount,
            cancellationToken);

    public Task<GetDocumentOutcome> GetAsync(string id, GetDocumentOptions options, CancellationToken cancellationToken = default) =>
        Transport.GetAsync<StoredDocument, GetDocumentOutcome>(
            DocumentPath(id, options),
            SdkWireJsonContext.Default.StoredDocument,
            static body => body,
            cancellationToken);

    public DocumentSearch Search(string query) => new(this, query);

    public Task<SearchDocumentsOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<QueryResponse, SearchDocumentsOutcome>(
            HttpMethod.Post,
            SearchPath,
            SearchContent(request),
            SdkWireJsonContext.Default.QueryResponse,
            static body => body,
            cancellationToken);

    internal string ListPath(ListDocumentsOptions? options)
    {
        if (options is null)
        {
            return DocumentsPath;
        }
        if (options.Limit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(options));
        }
        if (options.Offset is { } offset)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset, nameof(options));
        }
        return SdkPath.WithQuery(
            DocumentsPath,
            ("limit", options.Limit?.ToString(CultureInfo.InvariantCulture)),
            ("offset", options.Offset?.ToString(CultureInfo.InvariantCulture)),
            ("cursor", options.Cursor),
            ("includeTotal", options.IncludeTotal is { } total ? (total ? "true" : "false") : null),
            ("sort", SortQuery(options.Sort)),
            ("include", NameList(options.Include)),
            ("select", NameList(options.Select)),
            ("where", options.Where is { } where ? JsonSerializer.Serialize(where, SdkWireJsonContext.Default.FilterNode) : null));
    }

    internal string DocumentPath(string id, GetDocumentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SdkPath.WithQuery(
            DocumentPath(id),
            ("include", NameList(options.Include)),
            ("select", NameList(options.Select)));
    }

    internal static HttpContent SearchContent(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Limit, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegative(request.Offset, nameof(request));
        return SdkTransport.Json(request, SdkWireJsonContext.Default.SearchRequest);
    }

    internal static CountDocumentsOutcome ReadCount(AggregateResponse response)
    {
        if (response.Rows.Count == 0)
        {
            return 0L;
        }
        if (response.Rows[0].TryGetValue(CountAlias, out var value) && value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var count))
            {
                return count;
            }
            if (value.TryGetDouble(out var approximate) && approximate >= 0 && approximate <= long.MaxValue)
            {
                return (long)approximate;
            }
        }
        return (ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "The aggregate response did not carry a numeric count.");
    }

    internal static string? SortQuery(IReadOnlyList<SortSpec>? sort)
    {
        if (sort is not { Count: > 0 })
        {
            return null;
        }
        var entries = new string[sort.Count];
        for (var i = 0; i < sort.Count; i++)
        {
            var spec = sort[i];
            ArgumentNullException.ThrowIfNull(spec, nameof(sort));
            ArgumentException.ThrowIfNullOrEmpty(spec.Field, nameof(sort));
            entries[i] = spec.Direction == SortDirection.Desc ? $"-{spec.Field}" : spec.Field;
        }
        return string.Join(',', entries);
    }

    internal static string? NameList(IEnumerable<string>? names)
    {
        if (names is null)
        {
            return null;
        }
        var items = names.ToArray();
        foreach (var name in items)
        {
            ArgumentException.ThrowIfNullOrEmpty(name, nameof(names));
        }
        return items.Length > 0 ? string.Join(',', items) : null;
    }
}
