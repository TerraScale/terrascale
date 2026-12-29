namespace TerraScale;

public sealed record DocumentBatch<TDocument>(IReadOnlyList<TDocument?> Items) where TDocument : class
{
    public IReadOnlyList<UndecodableDocument> Undecodable { get; init; } = [];

    internal static DocumentBatch<TDocument> Repeat(int count, TDocument? document)
    {
        var items = new TDocument?[count];
        if (document is not null) { Array.Fill(items, document); }
        return new DocumentBatch<TDocument>(items);
    }
}

public readonly union GetManyOutcome<TDocument>(DocumentBatch<TDocument>, ApiFailure)
    : ISdkOutcome<GetManyOutcome<TDocument>> where TDocument : class
{
    static GetManyOutcome<TDocument> ISdkOutcome<GetManyOutcome<TDocument>>.FromFailure(ApiFailure failure) => failure;
}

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
        if (CanGetSingle(requested, options))
        {
            return await GetAsync(requested[0], options ?? new GetDocumentOptions(), cancellationToken).ConfigureAwait(false) switch
            {
                StoredDocument row => DocumentBatch<StoredDocument>.Repeat(requested.Length, row),
                ApiFailure failure when failure is NotFound { Code: ApiErrorCodes.DocumentNotFound } =>
                    DocumentBatch<StoredDocument>.Repeat(requested.Length, null),
                ApiFailure failure => failure,
            };
        }
        return await QueryAsync(BatchQuery(requested, options), cancellationToken).ConfigureAwait(false) switch
        {
            ApiFailure failure => failure,
            QueryResponse page => OrderBatch(requested, page.Items, static row => row.Id),
        };
    }

    internal static bool CanGetSingle(string[] ids, GetDocumentOptions? options)
    {
        static bool Simple(string value) => value is { Length: >= 1 and <= 128 }
            && !value.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-".AsSpan());

        if (!Simple(ids[0]) || options?.Include is not (null or IReadOnlyCollection<string> { Count: 0 })) { return false; }
        if (options?.Select is not null && (options.Select is not IReadOnlyList<string> fields || fields.Count > 8
            || !fields.All(Simple))) { return false; }
        for (var i = 1; i < ids.Length; i++)
        {
            if (!string.Equals(ids[0], ids[i], StringComparison.Ordinal)) { return false; }
        }
        return true;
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
        if (CollectionClient.CanGetSingle(requested, options))
        {
            var path = options is null ? Untyped.DocumentPath(requested[0]) : Untyped.DocumentPath(requested[0], options);
            var single = await Transport.SendRawJsonAsync<GetManyOutcome<TypedDocument<T>>>(
                HttpMethod.Get, path, null, (body, response) => TypedDocumentReader.ReadDocument(body.Span, _typeInfo, Codec) switch
                {
                    TypedDocument<T> row => DocumentBatch<TypedDocument<T>>.Repeat(requested.Length, row),
                    InvalidTypedDocument invalid => DocumentBatch<TypedDocument<T>>.Repeat(requested.Length, null) with
                    {
                        Undecodable = [new UndecodableDocument(invalid.DocumentId, invalid.Detail)],
                    },
                    EmptyTypedBody => (ApiFailure)EmptyBody(response),
                }, cancellationToken).ConfigureAwait(false);
            return single is ApiFailure failure && failure is NotFound { Code: ApiErrorCodes.DocumentNotFound }
                ? DocumentBatch<TypedDocument<T>>.Repeat(requested.Length, null)
                : single;
        }
        return await QueryAsync(CollectionClient.BatchQuery(requested, options), cancellationToken).ConfigureAwait(false) switch
        {
            ApiFailure failure => failure,
            TypedQueryPage<T> page => CollectionClient.OrderBatch(requested, page.Items, static row => row.Id) with { Undecodable = page.Undecodable },
        };
    }
}
