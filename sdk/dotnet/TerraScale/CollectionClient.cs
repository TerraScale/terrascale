using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale;

public sealed partial class CollectionClient
{
    internal const string LastEventIdHeader = "Last-Event-ID";

    internal const string EventStreamMediaType = "text/event-stream";

    private readonly string _documentsPath;
    private readonly string _documentsPrefix;
    private readonly string _countPath;
    private readonly string _searchPath;
    private readonly string _queryPath;
    private readonly string _aggregatePath;
    private readonly string _vectorSearchPath;
    private readonly string _bulkInsertPath;
    private readonly string _descriptionPath;
    private readonly string _eventsPath;

    internal CollectionClient(DatabaseClient database, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Database = database;
        Name = name;
        Path = database.CollectionPath(name);
        _documentsPath = $"{Path}/documents";
        _documentsPrefix = $"{_documentsPath}/";
        _countPath = $"{Path}/count";
        _searchPath = $"{Path}/search";
        _queryPath = $"{Path}/query";
        _aggregatePath = $"{Path}/aggregate";
        _vectorSearchPath = $"{Path}/vector-search";
        _bulkInsertPath = $"{Path}/bulk/insert";
        _descriptionPath = $"{Path}/description";
        _eventsPath = $"{Path}/events";
    }

    public DatabaseClient Database { get; }

    public string Name { get; }

    internal SdkTransport Transport => Database.Transport;

    internal string Path { get; }

    internal string DocumentsPath => _documentsPath;

    internal string CountPath => _countPath;

    internal string SearchPath => _searchPath;

    internal string QueryPath => _queryPath;

    internal string AggregatePath => _aggregatePath;

    internal string VectorSearchPath => _vectorSearchPath;

    internal string BulkInsertPath => _bulkInsertPath;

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

    public Task<SetCollectionDescriptionOutcome> SetDescriptionAsync(
        string description,
        string? expectedDescription = null,
        CancellationToken cancellationToken = default) =>
        Transport.SendBodyAsync<SetCollectionDescriptionRequest, CollectionDefinition, SetCollectionDescriptionOutcome>(
            HttpMethod.Put,
            _descriptionPath,
            new SetCollectionDescriptionRequest(description, expectedDescription),
            SdkWireJsonContext.Default.SetCollectionDescriptionRequest,
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);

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
        SendDocumentAsync<InsertDocumentOutcome>(
            HttpMethod.Post,
            DocumentsPath,
            ElementContent(document),
            static body => body,
            cancellationToken);

    public Task<InsertDocumentOutcome> InsertAsync(JsonObject document, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<InsertDocumentOutcome>(
            HttpMethod.Post,
            DocumentsPath,
            ObjectContent(document),
            static body => body,
            cancellationToken);

    public Task<InsertDocumentOutcome> InsertAsync(IReadOnlyDictionary<string, object?> document, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<InsertDocumentOutcome>(
            HttpMethod.Post,
            DocumentsPath,
            SdkDynamicWriter.Content(document),
            static body => body,
            cancellationToken);

    public Task<GetDocumentOutcome> GetAsync(string id, CancellationToken cancellationToken = default) =>
        Transport.SendReadAsync<StoredDocument, GetDocumentOutcome>(
            HttpMethod.Get,
            DocumentPath(id),
            null,
            StoredDocumentReader.ReadDocument,
            static body => body,
            cancellationToken);

    public Task<GetDocumentOutcome> GetAsync(string id, IEnumerable<string> include, CancellationToken cancellationToken = default) =>
        Transport.SendReadAsync<StoredDocument, GetDocumentOutcome>(
            HttpMethod.Get,
            DocumentPath(id, include),
            null,
            StoredDocumentReader.ReadDocument,
            static body => body,
            cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(string id, JsonElement changes, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpdateDocumentOutcome>(
            HttpMethod.Patch,
            DocumentPath(id),
            ElementContent(changes),
            static body => body,
            cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpdateDocumentOutcome>(
            HttpMethod.Patch,
            DocumentPath(id),
            ObjectContent(changes),
            static body => body,
            cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpdateDocumentOutcome>(
            HttpMethod.Patch,
            DocumentPath(id),
            SdkDynamicWriter.Content(changes),
            static body => body,
            cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(string id, JsonElement document, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpsertDocumentOutcome>(
            HttpMethod.Put,
            DocumentPath(id),
            ElementContent(document),
            static body => body,
            cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(string id, JsonObject document, CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpsertDocumentOutcome>(
            HttpMethod.Put,
            DocumentPath(id),
            ObjectContent(document),
            static body => body,
            cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(
        string id,
        IReadOnlyDictionary<string, object?> document,
        CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpsertDocumentOutcome>(
            HttpMethod.Put,
            DocumentPath(id),
            SdkDynamicWriter.Content(document),
            static body => body,
            cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<DeletedResponse, DeleteDocumentOutcome>(
            DocumentPath(id),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public DocumentQuery Query() => new(this);

    public Task<QueryDocumentsOutcome> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CanonicalQuery.TryBuildQueryGetPath(DocumentsPath, request) is { } getPath)
        {
            return Transport.SendReadAsync<QueryResponse, QueryDocumentsOutcome>(
                HttpMethod.Get,
                getPath,
                null,
                StoredDocumentReader.ReadPage,
                static body => body,
                cancellationToken);
        }
        return Transport.SendReadAsync<QueryResponse, QueryDocumentsOutcome>(
            HttpMethod.Post,
            QueryPath,
            SdkTransport.Json(request, SdkWireJsonContext.Default.QueryRequest),
            StoredDocumentReader.ReadPage,
            static body => body,
            cancellationToken);
    }

    public AggregateBuilder Aggregate() => new(this);

    public Task<AggregateDocumentsOutcome> AggregateAsync(AggregateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<AggregateRequest, AggregateResponse, AggregateDocumentsOutcome>(
            HttpMethod.Post,
            _aggregatePath,
            request,
            SdkWireJsonContext.Default.AggregateRequest,
            SdkWireJsonContext.Default.AggregateResponse,
            body => CheckAggregateAnswer(request, body),
            cancellationToken);
    }

    private const string AggregateNumbersIgnored = "The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it.";
    private const string AggregateExplainIgnored = "The server ignored explain: true. Every server must run a version that supports it.";

    private static AggregateDocumentsOutcome CheckAggregateAnswer(AggregateRequest request, AggregateResponse answer)
    {
        if (request.Numbers == AggregateNumbers.Text && answer.Numbers != AggregateNumbers.Text)
        {
            return (ApiFailure)new UnexpectedResponse(200, "aggregate_option_ignored", AggregateNumbersIgnored);
        }
        if (request.Explain && answer.Plan is null)
        {
            return (ApiFailure)new UnexpectedResponse(200, "aggregate_option_ignored", AggregateExplainIgnored);
        }
        return answer;
    }

    public Task<SearchDocumentsOutcome> SearchAsync(
        string query,
        int limit = 20,
        int offset = 0,
        CancellationToken cancellationToken = default) =>
        SearchAsync(new SearchRequest(query, limit, offset), cancellationToken);

    public async Task<SubscribeCollectionOutcome> SubscribeAsync(
        SubscribeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effective = options ?? new SubscribeOptions();
        var scope = new ChangeStreamScope(_eventsPath, Database.ProjectId, Database.Name, Name, Resumable: true);
        var opened = await ChangeSubscription.ConnectAsync(Transport, scope, effective, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SseConnection connection => new CollectionSubscription(this, new ChangeSubscription(Transport, scope, effective, connection)),
            ApiFailure failure => failure,
        };
    }

    internal string DocumentPath(string id) => string.Concat(_documentsPrefix, SdkPath.Segment(id));

    internal string DocumentPath(string id, IEnumerable<string> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        if (include is ICollection<string> { Count: 0 })
        {
            return DocumentPath(id);
        }
        var relations = include.ToArray();
        foreach (var relation in relations)
        {
            ArgumentException.ThrowIfNullOrEmpty(relation);
        }
        return relations.Length > 0 ? $"{DocumentPath(id)}?include={SdkPath.List(relations)}" : DocumentPath(id);
    }

    internal Task<TOutcome> SendDocumentAsync<TOutcome>(
        HttpMethod method,
        string path,
        HttpContent content,
        Func<StoredDocument, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        Transport.SendReadAsync(method, path, content, StoredDocumentReader.ReadDocument, onSuccess, cancellationToken);

    internal static HttpContent ElementContent(JsonElement document) =>
        SdkTransport.Json(document, SdkWireJsonContext.Default.JsonElement);

    internal static HttpContent ObjectContent(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return SdkTransport.Json(document, SdkWireJsonContext.Default.JsonObject);
    }

    internal static JsonElement ToElement(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.SerializeToElement(document, SdkWireJsonContext.Default.JsonObject);
    }

    internal static JsonElement ToElement(IReadOnlyDictionary<string, object?> document) => SdkDynamicWriter.ToElement(document);
}
