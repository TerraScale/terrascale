namespace TerraScale;

public sealed record DocumentBatch<TDocument>(IReadOnlyList<TDocument?> Items) where TDocument : class
{
    public IReadOnlyList<UndecodableDocument> Undecodable { get; init; } = [];
}

public readonly union GetManyOutcome<TDocument>(DocumentBatch<TDocument>, ApiFailure) where TDocument : class;

public sealed partial class CollectionClient
{
    public async Task<GetManyOutcome<StoredDocument>> GetManyAsync(
        IReadOnlyList<string> ids, GetDocumentOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > 500 || ids.Any(string.IsNullOrEmpty))
        {
            return InvalidBatch();
        }

        if (ids.Count == 0) { return new DocumentBatch<StoredDocument>([]); }
        var requested = ids.ToArray();
        return await QueryAsync(BatchQuery(requested, options), cancellationToken).ConfigureAwait(false) switch
        {
            ApiFailure failure => failure,
            QueryResponse page => OrderBatch(requested, page.Items, static row => row.Id),
        };
    }

    internal static ApiFailure InvalidBatch() =>
        new ValidationFailed(ApiErrorCodes.ValidationError, "GetMany accepts up to 500 non-empty document IDs.");

    internal static QueryRequest BatchQuery(string[] ids, GetDocumentOptions? options)
    {
        var keys = ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(static id => (FilterValue)id).ToArray();
        return new QueryRequest(Filter.In("id", keys), Limit: keys.Length,
            Include: options?.Include?.Select(static relation => new IncludeSpec(relation)).ToArray(),
            Select: options?.Select?.ToArray()) { IncludeTotal = false };
    }

    internal static DocumentBatch<TDocument> OrderBatch<TDocument>(
        string[] ids, IReadOnlyList<TDocument> rows, Func<TDocument, string> key) where TDocument : class
    {
        var byId = rows.ToDictionary(key, StringComparer.Ordinal);
        return new DocumentBatch<TDocument>(Array.ConvertAll(ids, id => byId.GetValueOrDefault(id)));
    }
}

public sealed partial class CollectionClient<T>
{
    public async Task<GetManyOutcome<TypedDocument<T>>> GetManyAsync(
        IReadOnlyList<string> ids, GetDocumentOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > 500 || ids.Any(string.IsNullOrEmpty))
        {
            return CollectionClient.InvalidBatch();
        }

        if (ids.Count == 0) { return new DocumentBatch<TypedDocument<T>>([]); }
        var requested = ids.ToArray();
        return await QueryAsync(CollectionClient.BatchQuery(requested, options), cancellationToken).ConfigureAwait(false) switch
        {
            ApiFailure failure => failure,
            TypedQueryPage<T> page => CollectionClient.OrderBatch(requested, page.Items, static row => row.Id) with { Undecodable = page.Undecodable },
        };
    }
}
