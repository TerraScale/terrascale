using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

public sealed class CollectionClient
{
    internal const string LastEventIdHeader = "Last-Event-ID";

    internal const string EventStreamMediaType = "text/event-stream";

    internal CollectionClient(DatabaseClient database, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Database = database;
        Name = name;
        Path = database.CollectionPath(name);
    }

    public DatabaseClient Database { get; }

    public string Name { get; }

    internal SdkTransport Transport => Database.Transport;

    internal string Path { get; }

    internal string DocumentsPath => $"{Path}/documents";

    internal string SearchPath => $"{Path}/search";

    internal string QueryPath => $"{Path}/query";

    public Task<CreateCollectionOutcome> CreateCollectionAsync(CancellationToken cancellationToken = default) =>
        Database.CreateCollectionAsync(new CreateCollectionRequest(Name), cancellationToken);

    public Task<CreateCollectionOutcome> CreateCollectionAsync(CollectionMode mode, CancellationToken cancellationToken = default) =>
        Database.CreateCollectionAsync(Name, mode, cancellationToken);

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        CollectionSchemaBuilder schema,
        CancellationToken cancellationToken = default) =>
        Database.CreateCollectionAsync(Name, schema, cancellationToken);

    public Task<GetCollectionOutcome> GetDefinitionAsync(CancellationToken cancellationToken = default) =>
        Database.GetCollectionAsync(Name, cancellationToken);

    public Task<DropCollectionOutcome> DropAsync(CancellationToken cancellationToken = default) =>
        Database.DropCollectionAsync(Name, cancellationToken);

    public Task<AddFieldOutcome> AddFieldAsync(FieldDefinition field, CancellationToken cancellationToken = default) =>
        Database.AddFieldAsync(Name, field, cancellationToken);

    public Task<AddFieldOutcome> AddFieldAsync(
        string name,
        FieldType type,
        Func<FieldBuilder, FieldBuilder>? configure = null,
        CancellationToken cancellationToken = default) =>
        Database.AddFieldAsync(Name, CollectionSchemaBuilder.DefineField(name, type, configure), cancellationToken);

    public Task<AddRelationOutcome> AddRelationAsync(RelationDefinition relation, CancellationToken cancellationToken = default) =>
        Database.AddRelationAsync(Name, relation, cancellationToken);

    public Task<AddRelationOutcome> AddRelationAsync(
        string name,
        string targetCollection,
        string localField,
        string targetField = "id",
        bool many = false,
        CancellationToken cancellationToken = default) =>
        Database.AddRelationAsync(Name, name, targetCollection, localField, targetField, many, cancellationToken);

    public Task<CreateIndexOutcome> CreateIndexAsync(CreateIndexRequest request, CancellationToken cancellationToken = default) =>
        Database.CreateIndexAsync(Name, request, cancellationToken);

    public Task<CreateIndexOutcome> CreateIndexAsync(
        string name,
        IReadOnlyList<string> fields,
        bool unique = false,
        CancellationToken cancellationToken = default) =>
        Database.CreateIndexAsync(Name, name, fields, unique, cancellationToken);

    public Task<DropIndexOutcome> DropIndexAsync(string index, CancellationToken cancellationToken = default) =>
        Database.DropIndexAsync(Name, index, cancellationToken);

    public Task<InsertDocumentOutcome> InsertAsync(JsonElement document, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, InsertDocumentOutcome>(
            HttpMethod.Post,
            DocumentsPath,
            ElementContent(document),
            SdkJson.TypeInfo<StoredDocument>(),
            static body => body,
            cancellationToken);

    public Task<InsertDocumentOutcome> InsertAsync(JsonObject document, CancellationToken cancellationToken = default) =>
        InsertAsync(ToElement(document), cancellationToken);

    public Task<InsertDocumentOutcome> InsertAsync(IReadOnlyDictionary<string, object?> document, CancellationToken cancellationToken = default) =>
        InsertAsync(ToElement(document), cancellationToken);

    public Task<GetDocumentOutcome> GetAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync(id, [], cancellationToken);

    public Task<GetDocumentOutcome> GetAsync(string id, IEnumerable<string> include, CancellationToken cancellationToken = default) =>
        Transport.GetAsync<StoredDocument, GetDocumentOutcome>(DocumentPath(id, include), static body => body, cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(string id, JsonElement changes, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, UpdateDocumentOutcome>(
            HttpMethod.Patch,
            DocumentPath(id),
            ElementContent(changes),
            SdkJson.TypeInfo<StoredDocument>(),
            static body => body,
            cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, ToElement(changes), cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(id, ToElement(changes), cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(string id, JsonElement document, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, UpsertDocumentOutcome>(
            HttpMethod.Put,
            DocumentPath(id),
            ElementContent(document),
            SdkJson.TypeInfo<StoredDocument>(),
            static body => body,
            cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(string id, JsonObject document, CancellationToken cancellationToken = default) =>
        UpsertAsync(id, ToElement(document), cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(
        string id,
        IReadOnlyDictionary<string, object?> document,
        CancellationToken cancellationToken = default) =>
        UpsertAsync(id, ToElement(document), cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<DeletedResponse, DeleteDocumentOutcome>(DocumentPath(id), static body => body, cancellationToken);

    public DocumentQuery Query() => new(this);

    public Task<QueryDocumentsOutcome> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<QueryRequest, QueryResponse, QueryDocumentsOutcome>(
            HttpMethod.Post,
            QueryPath,
            request,
            static body => body,
            cancellationToken);
    }

    public AggregateBuilder Aggregate() => new(this);

    public Task<AggregateDocumentsOutcome> AggregateAsync(AggregateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<AggregateRequest, AggregateResponse, AggregateDocumentsOutcome>(
            HttpMethod.Post,
            $"{Path}/aggregate",
            request,
            static body => body,
            cancellationToken);
    }

    public Task<SearchDocumentsOutcome> SearchAsync(
        string query,
        int limit = 20,
        int offset = 0,
        CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<QueryResponse, SearchDocumentsOutcome>(
            HttpMethod.Post,
            SearchPath,
            SearchContent(query, limit, offset),
            SdkJson.TypeInfo<QueryResponse>(),
            static body => body,
            cancellationToken);

    public async Task<SubscribeCollectionOutcome> SubscribeAsync(
        SubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effective = options ?? new SubscribeOptions();
        var opened = await OpenEventsAsync(effective, effective.LastEventId, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SseConnection connection => new CollectionSubscription(this, effective, connection),
            ApiFailure failure => failure,
        };
    }

    internal Task<SseOpenOutcome> OpenEventsAsync(SubscribeOptions options, string? lastEventId, CancellationToken cancellationToken)
    {
        IReadOnlyList<KeyValuePair<string, string>> headers = lastEventId is { Length: > 0 } id
            ? [new(LastEventIdHeader, id)]
            : [];
        var afterSeq = lastEventId is { Length: > 0 } || options.AfterSeq is not { } seq
            ? null
            : seq.ToString(CultureInfo.InvariantCulture);
        return Transport.SendStreamAsync<SseOpenOutcome>(
            HttpMethod.Get,
            SdkPath.WithQuery($"{Path}/events", ("afterSeq", afterSeq)),
            EventStreamMediaType,
            headers,
            static (response, stream) => new SseConnection(response, stream),
            cancellationToken);
    }

    internal string DocumentPath(string id) => $"{DocumentsPath}/{SdkPath.Segment(id)}";

    internal string DocumentPath(string id, IEnumerable<string> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        var relations = include.ToArray();
        foreach (var relation in relations)
        {
            ArgumentException.ThrowIfNullOrEmpty(relation);
        }
        return relations.Length > 0 ? $"{DocumentPath(id)}?include={SdkPath.List(relations)}" : DocumentPath(id);
    }

    internal static ByteArrayContent ElementContent(JsonElement document) =>
        SdkTransport.Json(document, SdkJson.TypeInfo<JsonElement>());

    internal static ByteArrayContent SearchContent(string query, int limit, int offset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return SdkTransport.Json(new SearchRequest(query, limit, offset), SdkJson.TypeInfo<SearchRequest>());
    }

    internal static JsonElement ToElement(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.SerializeToElement(document, SdkJson.TypeInfo<JsonObject>());
    }

    internal static JsonElement ToElement(IReadOnlyDictionary<string, object?> document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.SerializeToElement(document, SdkJson.TypeInfo<IReadOnlyDictionary<string, object?>>());
    }
}
