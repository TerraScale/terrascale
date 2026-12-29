using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed partial class CollectionClient<T>
{
    private readonly JsonTypeInfo<T> _typeInfo;

    internal CollectionClient(CollectionClient collection, JsonTypeInfo<T> jsonTypeInfo, ITerraScaleDocumentCodec<T>? codec = null)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        Untyped = collection;
        _typeInfo = jsonTypeInfo;
        Codec = codec;
    }

    public CollectionClient Untyped { get; }

    public string Name => Untyped.Name;

    internal ITerraScaleDocumentCodec<T>? Codec { get; }

    private SdkTransport Transport => Untyped.Transport;

    public Task<CreateCollectionOutcome> CreateCollectionAsync(CancellationToken cancellationToken = default) =>
        Untyped.CreateCollectionAsync(cancellationToken);

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        CollectionSchemaBuilder schema,
        CancellationToken cancellationToken = default) =>
        Untyped.CreateCollectionAsync(schema, cancellationToken);

    public Task<GetCollectionOutcome> GetDefinitionAsync(CancellationToken cancellationToken = default) =>
        Untyped.GetDefinitionAsync(cancellationToken);

    public Task<SetCollectionDescriptionOutcome> SetDescriptionAsync(
        string description,
        string? expectedDescription = null,
        CancellationToken cancellationToken = default) =>
        Untyped.SetDescriptionAsync(description, expectedDescription, cancellationToken);

    public Task<DropCollectionOutcome> DropAsync(CancellationToken cancellationToken = default) =>
        Untyped.DropAsync(cancellationToken);

    public Task<AddFieldOutcome> AddFieldAsync(FieldDefinition field, CancellationToken cancellationToken = default) =>
        Untyped.AddFieldAsync(field, cancellationToken);

    public Task<AddRelationOutcome> AddRelationAsync(RelationDefinition relation, CancellationToken cancellationToken = default) =>
        Untyped.AddRelationAsync(relation, cancellationToken);

    public Task<CreateIndexOutcome> CreateIndexAsync(CreateIndexRequest request, CancellationToken cancellationToken = default) =>
        Untyped.CreateIndexAsync(request, cancellationToken);

    public Task<CreateIndexOutcome> CreateIndexAsync(
        string name,
        IReadOnlyList<string> fields,
        bool unique = false,
        CancellationToken cancellationToken = default) =>
        Untyped.CreateIndexAsync(name, fields, unique, cancellationToken);

    public Task<DropIndexOutcome> DropIndexAsync(string index, CancellationToken cancellationToken = default) =>
        Untyped.DropIndexAsync(index, cancellationToken);

    public Task<InsertTypedDocumentOutcome<T>> InsertAsync(T document, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<InsertTypedDocumentOutcome<T>>(
            HttpMethod.Post,
            Untyped.DocumentsPath,
            DocumentContent(document),
            static typed => typed,
            cancellationToken);

    public Task<BulkInsertTypedDocumentsOutcome<T>> BulkInsertAsync(IReadOnlyList<T> documents, CancellationToken cancellationToken = default) =>
        BulkInsertContent.CountFailure(documents) is { } invalid
            ? Task.FromResult<BulkInsertTypedDocumentsOutcome<T>>(invalid)
            : Transport.SendRawJsonAsync<BulkInsertTypedDocumentsOutcome<T>>(
                HttpMethod.Post,
                Untyped.BulkInsertPath,
                BulkInsertContent.Typed(documents, _typeInfo, Codec),
                ReadBulkInsert,
                cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(string id, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<GetTypedDocumentOutcome<T>>(
            HttpMethod.Get,
            Untyped.DocumentPath(id),
            null,
            static typed => typed,
            cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(
        string id,
        IEnumerable<string> include,
        CancellationToken cancellationToken = default) =>
        SendDocumentAsync<GetTypedDocumentOutcome<T>>(
            HttpMethod.Get,
            Untyped.DocumentPath(id, include),
            null,
            static typed => typed,
            cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(string id, T document, CancellationToken cancellationToken = default) =>
        SendPatchAsync(Untyped.DocumentPath(id), DocumentContent(document), cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default) =>
        SendPatchAsync(Untyped.DocumentPath(id), CollectionClient.ObjectContent(changes), cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        CancellationToken cancellationToken = default) =>
        SendPatchAsync(Untyped.DocumentPath(id), SdkDynamicWriter.Content(changes), cancellationToken);

    public Task<UpsertTypedDocumentOutcome<T>> UpsertAsync(string id, T document, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpsertTypedDocumentOutcome<T>>(
            HttpMethod.Put,
            Untyped.DocumentPath(id),
            DocumentContent(document),
            static typed => typed,
            cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        Untyped.DeleteAsync(id, cancellationToken);

    public DocumentQuery<T> Query() => new(this);

    public Task<QueryTypedDocumentsOutcome<T>> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CanonicalQuery.TryBuildQueryGetPath(Untyped.DocumentsPath, request) is { } getPath)
        {
            return SendPageAsync<QueryTypedDocumentsOutcome<T>>(
                HttpMethod.Get,
                getPath,
                null,
                static page => page,
                cancellationToken);
        }
        return SendPageAsync<QueryTypedDocumentsOutcome<T>>(
            HttpMethod.Post,
            Untyped.QueryPath,
            SdkTransport.Json(request, SdkWireJsonContext.Default.QueryRequest),
            static page => page,
            cancellationToken);
    }

    public Task<VectorSearchOutcome> VectorSearchAsync(VectorSearchRequest request, CancellationToken cancellationToken = default) =>
        Untyped.VectorSearchAsync(request, cancellationToken);

    public Task<VectorSearchOutcome> VectorSearchAsync(
        string field,
        IReadOnlyList<float> vector,
        FilterNode? where = null,
        int limit = VectorSearchRequest.DefaultLimit,
        CancellationToken cancellationToken = default) =>
        Untyped.VectorSearchAsync(field, vector, where, limit, cancellationToken);

    public AggregateBuilder Aggregate() => Untyped.Aggregate();

    public Task<AggregateDocumentsOutcome> AggregateAsync(AggregateRequest request, CancellationToken cancellationToken = default) =>
        Untyped.AggregateAsync(request, cancellationToken);

    public Task<SearchTypedDocumentsOutcome<T>> SearchAsync(
        string query,
        int limit = 20,
        int offset = 0,
        CancellationToken cancellationToken = default) =>
        SearchAsync(new SearchRequest(query, limit, offset), cancellationToken);

    public async Task<SubscribeTypedCollectionOutcome<T>> SubscribeAsync(
        SubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var subscribed = await Untyped.SubscribeAsync(options, cancellationToken).ConfigureAwait(false);
        return subscribed switch
        {
            CollectionSubscription subscription => new CollectionSubscription<T>(subscription, _typeInfo, Codec),
            ApiFailure failure => failure,
        };
    }

    internal HttpContent DocumentContent(T document) => SdkTransport.Json(document, _typeInfo, Codec);

    private Task<UpdateTypedDocumentOutcome<T>> SendPatchAsync(string path, HttpContent content, CancellationToken cancellationToken) =>
        SendDocumentAsync<UpdateTypedDocumentOutcome<T>>(HttpMethod.Patch, path, content, static typed => typed, cancellationToken);

    private Task<TOutcome> SendDocumentAsync<TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        Func<TypedDocument<T>, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        Transport.SendRawJsonAsync<TOutcome>(
            method,
            path,
            content,
            (body, response) => ReadDocument<TOutcome>(body, response, onSuccess),
            cancellationToken);

    private Task<TOutcome> SendPageAsync<TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        Func<TypedQueryPage<T>, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        Transport.SendRawJsonAsync<TOutcome>(
            method,
            path,
            content,
            (body, response) => ReadPage<TOutcome>(body, response, onSuccess),
            cancellationToken);

    private TOutcome ReadDocument<TOutcome>(
        ReadOnlyMemory<byte> body,
        HttpResponseMessage response,
        Func<TypedDocument<T>, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome> =>
        TypedDocumentReader.ReadDocument(body.Span, _typeInfo, Codec) switch
        {
            TypedDocument<T> document => onSuccess(document),
            InvalidTypedDocument invalid => TOutcome.FromFailure(InvalidDocument(response, invalid)),
            EmptyTypedBody => TOutcome.FromFailure(EmptyBody(response)),
        };

    private TOutcome ReadPage<TOutcome>(
        ReadOnlyMemory<byte> body,
        HttpResponseMessage response,
        Func<TypedQueryPage<T>, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome> =>
        TypedDocumentReader.ReadQueryPage(body.Span, _typeInfo, Codec) switch
        {
            TypedQueryPage<T> page => onSuccess(page),
            EmptyTypedBody => TOutcome.FromFailure(EmptyBody(response)),
        };

    private BulkInsertTypedDocumentsOutcome<T> ReadBulkInsert(ReadOnlyMemory<byte> body, HttpResponseMessage response) =>
        TypedDocumentReader.ReadBulkInsert(body.Span, _typeInfo, Codec) switch
        {
            TypedBulkInsertResponse<T> inserted => inserted,
            InvalidTypedDocument invalid => (ApiFailure)InvalidDocument(response, invalid),
            EmptyTypedBody => (ApiFailure)EmptyBody(response),
        };

    private static UnexpectedResponse InvalidDocument(HttpResponseMessage response, InvalidTypedDocument invalid) =>
        new(
            (int)response.StatusCode,
            ApiErrorCodes.InvalidDocument,
            $"Document '{invalid.DocumentId}' does not match the requested type: {invalid.Detail}",
            SdkTransport.RequestIdOf(response));

    private static UnexpectedResponse EmptyBody(HttpResponseMessage response) =>
        new((int)response.StatusCode, ApiErrorCodes.EmptyResponse, "The response body was null.", SdkTransport.RequestIdOf(response));
}
