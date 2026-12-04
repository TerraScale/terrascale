using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed partial class CollectionClient<T>
{
    private readonly JsonTypeInfo<T> _typeInfo;

    internal CollectionClient(CollectionClient collection, JsonTypeInfo<T> jsonTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        Untyped = collection;
        _typeInfo = jsonTypeInfo;
    }

    public CollectionClient Untyped { get; }

    public string Name => Untyped.Name;

    private SdkTransport Transport => Untyped.Transport;

    public Task<CreateCollectionOutcome> CreateCollectionAsync(CancellationToken cancellationToken = default) =>
        Untyped.CreateCollectionAsync(cancellationToken);

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        CollectionSchemaBuilder schema,
        CancellationToken cancellationToken = default) =>
        Untyped.CreateCollectionAsync(schema, cancellationToken);

    public Task<GetCollectionOutcome> GetDefinitionAsync(CancellationToken cancellationToken = default) =>
        Untyped.GetDefinitionAsync(cancellationToken);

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
        Transport.SendJsonAsync<StoredDocument, InsertTypedDocumentOutcome<T>>(
            HttpMethod.Post,
            Untyped.DocumentsPath,
            SdkTransport.Json(document, _typeInfo),
            SdkJson.TypeInfo<StoredDocument>(),
            stored => ReadDocument<InsertTypedDocumentOutcome<T>>(stored, static typed => typed),
            cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync(id, [], cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(
        string id,
        IEnumerable<string> include,
        CancellationToken cancellationToken = default) =>
        Transport.GetAsync<StoredDocument, GetTypedDocumentOutcome<T>>(
            Untyped.DocumentPath(id, include),
            stored => ReadDocument<GetTypedDocumentOutcome<T>>(stored, static typed => typed),
            cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(string id, T document, CancellationToken cancellationToken = default) =>
        SendUpdateAsync(id, SdkTransport.Json(document, _typeInfo), cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return SendUpdateAsync(id, SdkTransport.Json(changes, SdkJson.TypeInfo<JsonObject>()), cancellationToken);
    }

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        CancellationToken cancellationToken = default) =>
        SendUpdateAsync(id, CollectionClient.ElementContent(CollectionClient.ToElement(changes)), cancellationToken);

    public Task<UpsertTypedDocumentOutcome<T>> UpsertAsync(string id, T document, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, UpsertTypedDocumentOutcome<T>>(
            HttpMethod.Put,
            Untyped.DocumentPath(id),
            SdkTransport.Json(document, _typeInfo),
            SdkJson.TypeInfo<StoredDocument>(),
            stored => ReadDocument<UpsertTypedDocumentOutcome<T>>(stored, static typed => typed),
            cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        Untyped.DeleteAsync(id, cancellationToken);

    public DocumentQuery<T> Query() => new(this);

    public Task<QueryTypedDocumentsOutcome<T>> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<QueryRequest, QueryResponse, QueryTypedDocumentsOutcome<T>>(
            HttpMethod.Post,
            Untyped.QueryPath,
            request,
            response => ReadPage<QueryTypedDocumentsOutcome<T>>(response, static page => page),
            cancellationToken);
    }

    public AggregateBuilder Aggregate() => Untyped.Aggregate();

    public Task<AggregateDocumentsOutcome> AggregateAsync(AggregateRequest request, CancellationToken cancellationToken = default) =>
        Untyped.AggregateAsync(request, cancellationToken);

    public Task<SearchTypedDocumentsOutcome<T>> SearchAsync(
        string query,
        int limit = 20,
        int offset = 0,
        CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<QueryResponse, SearchTypedDocumentsOutcome<T>>(
            HttpMethod.Post,
            Untyped.SearchPath,
            CollectionClient.SearchContent(query, limit, offset),
            SdkJson.TypeInfo<QueryResponse>(),
            response => ReadPage<SearchTypedDocumentsOutcome<T>>(response, static page => page),
            cancellationToken);

    public async Task<SubscribeTypedCollectionOutcome<T>> SubscribeAsync(
        SubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var subscribed = await Untyped.SubscribeAsync(options, cancellationToken).ConfigureAwait(false);
        return subscribed switch
        {
            CollectionSubscription subscription => new CollectionSubscription<T>(subscription, _typeInfo),
            ApiFailure failure => failure,
        };
    }

    private Task<UpdateTypedDocumentOutcome<T>> SendUpdateAsync(string id, HttpContent content, CancellationToken cancellationToken) =>
        SendPatchAsync(Untyped.DocumentPath(id), content, cancellationToken);

    private Task<UpdateTypedDocumentOutcome<T>> SendPatchAsync(string path, HttpContent content, CancellationToken cancellationToken) =>
        Transport.SendJsonAsync<StoredDocument, UpdateTypedDocumentOutcome<T>>(
            HttpMethod.Patch,
            path,
            content,
            SdkJson.TypeInfo<StoredDocument>(),
            stored => ReadDocument<UpdateTypedDocumentOutcome<T>>(stored, static typed => typed),
            cancellationToken);

    private TOutcome ReadDocument<TOutcome>(StoredDocument document, Func<TypedDocument<T>, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        TypedDocument<T>? typed;
        try
        {
            typed = ToTyped(document);
        }
        catch (JsonException ex)
        {
            return TOutcome.FromFailure(InvalidDocument(document, ex.Message));
        }
        return typed is { } value
            ? onSuccess(value)
            : TOutcome.FromFailure(InvalidDocument(document, "Document data deserialized to null."));
    }

    private TOutcome ReadPage<TOutcome>(QueryResponse response, Func<TypedQueryPage<T>, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        var items = new List<TypedDocument<T>>(response.Items.Count);
        foreach (var document in response.Items)
        {
            TypedDocument<T>? typed;
            try
            {
                typed = ToTyped(document);
            }
            catch (JsonException ex)
            {
                return TOutcome.FromFailure(InvalidDocument(document, ex.Message));
            }
            if (typed is not { } value)
            {
                return TOutcome.FromFailure(InvalidDocument(document, "Document data deserialized to null."));
            }
            items.Add(value);
        }
        return onSuccess(new TypedQueryPage<T>(items, response.Total, response.Limit, response.Offset) { NextCursor = response.NextCursor });
    }

    private TypedDocument<T>? ToTyped(StoredDocument document)
    {
        var element = JsonSerializer.SerializeToElement(document.Data, SdkJson.TypeInfo<IReadOnlyDictionary<string, JsonElement>>());
        return element.Deserialize(_typeInfo) is { } value
            ? new TypedDocument<T>(document.Id, document.CreatedAt, document.UpdatedAt, value, document.Data)
            : null;
    }

    private static UnexpectedResponse InvalidDocument(StoredDocument document, string detail) =>
        new(200, ApiErrorCodes.InvalidDocument, $"Document '{document.Id}' does not match the requested type: {detail}");
}
