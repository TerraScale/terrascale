using System.Text.Json;

namespace TerraScale;

public sealed partial class CollectionClient
{
    internal const string CountAlias = "count";

    public Task<QueryDocumentsOutcome> ListAsync(ListDocumentsOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (CanonicalQuery.TryBuildListGetPath(DocumentsPath, options) is { } getPath)
        {
            return Transport.SendReadAsync<QueryResponse, QueryDocumentsOutcome>(
                HttpMethod.Get,
                getPath,
                null,
                StoredDocumentReader.ReadPage,
                static body => body,
                cancellationToken);
        }
        return QueryAsync(CanonicalQuery.ToQueryRequest(options!), cancellationToken);
    }

    public Task<CountDocumentsOutcome> CountAsync(FilterNode? where = null, CancellationToken cancellationToken = default)
    {
        if (CanonicalQuery.TryBuildCountGetPath(CountPath, where) is { } getPath)
        {
            return Transport.GetAsync<CountDocumentsResponse, CountDocumentsOutcome>(
                getPath,
                SdkWireJsonContext.Default.CountDocumentsResponse,
                static body => body.Count,
                cancellationToken);
        }
        return Transport.SendBodyAsync<AggregateRequest, AggregateResponse, CountDocumentsOutcome>(
            HttpMethod.Post,
            AggregatePath,
            new AggregateRequest(where, null, [new AggregateMetric(CountAlias, AggregateFunction.Count)]),
            SdkWireJsonContext.Default.AggregateRequest,
            SdkWireJsonContext.Default.AggregateResponse,
            ReadCount,
            cancellationToken);
    }

    public Task<GetDocumentOutcome> GetAsync(string id, GetDocumentOptions options, CancellationToken cancellationToken = default) =>
        Transport.SendReadAsync<StoredDocument, GetDocumentOutcome>(
            HttpMethod.Get,
            DocumentPath(id, options),
            null,
            StoredDocumentReader.ReadDocument,
            static body => body,
            cancellationToken);

    public DocumentSearch Search(string query) => new(this, query);

    public Task<SearchDocumentsOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        if (CanonicalQuery.TryBuildSearchGetPath(SearchPath, request) is { } getPath)
        {
            return Transport.SendReadAsync<QueryResponse, SearchDocumentsOutcome>(
                HttpMethod.Get,
                getPath,
                null,
                StoredDocumentReader.ReadPage,
                static body => body,
                cancellationToken);
        }
        return Transport.SendReadAsync<QueryResponse, SearchDocumentsOutcome>(
            HttpMethod.Post,
            SearchPath,
            SearchContent(request),
            StoredDocumentReader.ReadPage,
            static body => body,
            cancellationToken);
    }

    public Task<VectorSearchOutcome> VectorSearchAsync(VectorSearchRequest request, CancellationToken cancellationToken = default)
    {
        CanonicalQuery.ValidateVectorSearchRequest(request);
        return Transport.SendBodyAsync<VectorSearchRequest, VectorSearchResponse, VectorSearchOutcome>(
            HttpMethod.Post,
            VectorSearchPath,
            request,
            SdkWireJsonContext.Default.VectorSearchRequest,
            SdkWireJsonContext.Default.VectorSearchResponse,
            static body => body,
            cancellationToken);
    }

    public Task<VectorSearchOutcome> VectorSearchAsync(
        string field,
        IReadOnlyList<float> vector,
        FilterNode? where = null,
        int limit = VectorSearchRequest.DefaultLimit,
        CancellationToken cancellationToken = default) =>
        VectorSearchAsync(new VectorSearchRequest(field, vector, where, limit), cancellationToken);

    internal string DocumentPath(string id, GetDocumentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SdkPath.WithQuery(
            DocumentPath(id),
            ("include", NameList(options.Include)),
            ("select", NameList(options.Select)));
    }

    public Task<SearchIdsOutcome> SearchIdsAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Select is { Count: > 0 } || request.Include is { Count: > 0 })
        {
            throw new ArgumentException("A search for ids returns no documents, so it takes no select and no include.", nameof(request));
        }
        var idsOnly = request with { IdsOnly = true, Scores = null };
        var getPath = CanonicalQuery.TryBuildSearchGetPath(SearchPath, idsOnly);
        return Transport.SendReadAsync<SearchHits, SearchIdsOutcome>(
            getPath is null ? HttpMethod.Post : HttpMethod.Get,
            getPath ?? SearchPath,
            getPath is null ? SearchContent(idsOnly) : null,
            StoredDocumentReader.ReadHits,
            static hits => hits,
            cancellationToken);
    }

    internal static HttpContent SearchContent(SearchRequest request)
    {
        CanonicalQuery.ValidateSearchRequest(request);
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
            if (spec.Expr is not null)
            {
                throw new ArgumentException("This read sorts by field names only; sort by an expression with a query.", nameof(sort));
            }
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
