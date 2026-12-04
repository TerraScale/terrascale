using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

public readonly union AddFieldOutcome(
    CollectionDefinition,
    CollectionNotFound,
    ValidationFailed,
    UniqueViolation,
    ForeignKeyViolation,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<AddFieldOutcome>
{
    static AddFieldOutcome ISdkOutcome<AddFieldOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "unique_violation" => new UniqueViolation(error.Message),
        "foreign_key_violation" => new ForeignKeyViolation(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static AddFieldOutcome ISdkOutcome<AddFieldOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static AddFieldOutcome ISdkOutcome<AddFieldOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static AddFieldOutcome ISdkOutcome<AddFieldOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static AddFieldOutcome ISdkOutcome<AddFieldOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateIndexOutcome(
    CollectionDefinition,
    CollectionNotFound,
    ValidationFailed,
    UniqueViolation,
    ForeignKeyViolation,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateIndexOutcome>
{
    static CreateIndexOutcome ISdkOutcome<CreateIndexOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "unique_violation" => new UniqueViolation(error.Message),
        "foreign_key_violation" => new ForeignKeyViolation(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateIndexOutcome ISdkOutcome<CreateIndexOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateIndexOutcome ISdkOutcome<CreateIndexOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateIndexOutcome ISdkOutcome<CreateIndexOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateIndexOutcome ISdkOutcome<CreateIndexOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DropIndexOutcome(
    DeletedResponse,
    CollectionNotFound,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DropIndexOutcome>
{
    static DropIndexOutcome ISdkOutcome<DropIndexOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DropIndexOutcome ISdkOutcome<DropIndexOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DropIndexOutcome ISdkOutcome<DropIndexOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DropIndexOutcome ISdkOutcome<DropIndexOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DropIndexOutcome ISdkOutcome<DropIndexOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union InsertDocumentOutcome(
    StoredDocument,
    CollectionNotFound,
    ValidationFailed,
    UniqueViolation,
    ForeignKeyViolation,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<InsertDocumentOutcome>
{
    static InsertDocumentOutcome ISdkOutcome<InsertDocumentOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "unique_violation" => new UniqueViolation(error.Message),
        "foreign_key_violation" => new ForeignKeyViolation(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static InsertDocumentOutcome ISdkOutcome<InsertDocumentOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static InsertDocumentOutcome ISdkOutcome<InsertDocumentOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static InsertDocumentOutcome ISdkOutcome<InsertDocumentOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static InsertDocumentOutcome ISdkOutcome<InsertDocumentOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetDocumentOutcome(
    StoredDocument,
    CollectionNotFound,
    DocumentNotFound,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetDocumentOutcome>
{
    static GetDocumentOutcome ISdkOutcome<GetDocumentOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "document_not_found" => new DocumentNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static GetDocumentOutcome ISdkOutcome<GetDocumentOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetDocumentOutcome ISdkOutcome<GetDocumentOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetDocumentOutcome ISdkOutcome<GetDocumentOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetDocumentOutcome ISdkOutcome<GetDocumentOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union UpdateDocumentOutcome(
    StoredDocument,
    CollectionNotFound,
    DocumentNotFound,
    ValidationFailed,
    UniqueViolation,
    ForeignKeyViolation,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<UpdateDocumentOutcome>
{
    static UpdateDocumentOutcome ISdkOutcome<UpdateDocumentOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "document_not_found" => new DocumentNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "unique_violation" => new UniqueViolation(error.Message),
        "foreign_key_violation" => new ForeignKeyViolation(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static UpdateDocumentOutcome ISdkOutcome<UpdateDocumentOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static UpdateDocumentOutcome ISdkOutcome<UpdateDocumentOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static UpdateDocumentOutcome ISdkOutcome<UpdateDocumentOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static UpdateDocumentOutcome ISdkOutcome<UpdateDocumentOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union UpsertDocumentOutcome(
    StoredDocument,
    CollectionNotFound,
    ValidationFailed,
    UniqueViolation,
    ForeignKeyViolation,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<UpsertDocumentOutcome>
{
    static UpsertDocumentOutcome ISdkOutcome<UpsertDocumentOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "unique_violation" => new UniqueViolation(error.Message),
        "foreign_key_violation" => new ForeignKeyViolation(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static UpsertDocumentOutcome ISdkOutcome<UpsertDocumentOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static UpsertDocumentOutcome ISdkOutcome<UpsertDocumentOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static UpsertDocumentOutcome ISdkOutcome<UpsertDocumentOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static UpsertDocumentOutcome ISdkOutcome<UpsertDocumentOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DeleteDocumentOutcome(
    DeletedResponse,
    CollectionNotFound,
    DocumentNotFound,
    ForeignKeyViolation,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DeleteDocumentOutcome>
{
    static DeleteDocumentOutcome ISdkOutcome<DeleteDocumentOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "document_not_found" => new DocumentNotFound(error.Message),
        "foreign_key_violation" => new ForeignKeyViolation(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DeleteDocumentOutcome ISdkOutcome<DeleteDocumentOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DeleteDocumentOutcome ISdkOutcome<DeleteDocumentOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DeleteDocumentOutcome ISdkOutcome<DeleteDocumentOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DeleteDocumentOutcome ISdkOutcome<DeleteDocumentOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union QueryDocumentsOutcome(
    QueryResponse,
    CollectionNotFound,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<QueryDocumentsOutcome>
{
    static QueryDocumentsOutcome ISdkOutcome<QueryDocumentsOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static QueryDocumentsOutcome ISdkOutcome<QueryDocumentsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static QueryDocumentsOutcome ISdkOutcome<QueryDocumentsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static QueryDocumentsOutcome ISdkOutcome<QueryDocumentsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static QueryDocumentsOutcome ISdkOutcome<QueryDocumentsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union AggregateDocumentsOutcome(
    AggregateResponse,
    CollectionNotFound,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<AggregateDocumentsOutcome>
{
    static AggregateDocumentsOutcome ISdkOutcome<AggregateDocumentsOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static AggregateDocumentsOutcome ISdkOutcome<AggregateDocumentsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static AggregateDocumentsOutcome ISdkOutcome<AggregateDocumentsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static AggregateDocumentsOutcome ISdkOutcome<AggregateDocumentsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static AggregateDocumentsOutcome ISdkOutcome<AggregateDocumentsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union SearchDocumentsOutcome(
    QueryResponse,
    CollectionNotFound,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<SearchDocumentsOutcome>
{
    static SearchDocumentsOutcome ISdkOutcome<SearchDocumentsOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static SearchDocumentsOutcome ISdkOutcome<SearchDocumentsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static SearchDocumentsOutcome ISdkOutcome<SearchDocumentsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static SearchDocumentsOutcome ISdkOutcome<SearchDocumentsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static SearchDocumentsOutcome ISdkOutcome<SearchDocumentsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class CollectionClient
{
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

    public Task<CreateCollectionOutcome> CreateCollectionAsync(CancellationToken cancellationToken = default) =>
        Database.CreateCollectionAsync(new CreateCollectionRequest(Name), cancellationToken);

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        CollectionSchemaBuilder schema,
        CancellationToken cancellationToken = default) =>
        Database.CreateCollectionAsync(Name, schema, cancellationToken);

    public Task<GetCollectionOutcome> GetDefinitionAsync(CancellationToken cancellationToken = default) =>
        Database.GetCollectionAsync(Name, cancellationToken);

    public Task<DropCollectionOutcome> DropAsync(CancellationToken cancellationToken = default) =>
        Database.DropCollectionAsync(Name, cancellationToken);

    public Task<AddFieldOutcome> AddFieldAsync(FieldDefinition field, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        return Transport.SendJsonAsync<CollectionDefinition, AddFieldOutcome>(
            HttpMethod.Post,
            $"{Path}/fields",
            SdkTransport.Json(new AddFieldRequest(field), SdkJsonContext.Default.AddFieldRequest),
            SdkJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);
    }

    public Task<CreateIndexOutcome> CreateIndexAsync(CreateIndexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendJsonAsync<CollectionDefinition, CreateIndexOutcome>(
            HttpMethod.Post,
            $"{Path}/indexes",
            SdkTransport.Json(request, SdkJsonContext.Default.CreateIndexRequest),
            SdkJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);
    }

    public Task<CreateIndexOutcome> CreateIndexAsync(
        string name,
        IReadOnlyList<string> fields,
        bool unique = false,
        CancellationToken cancellationToken = default) =>
        CreateIndexAsync(new CreateIndexRequest(name, fields, unique), cancellationToken);

    public Task<DropIndexOutcome> DropIndexAsync(string index, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<DeletedResponse, DropIndexOutcome>(
            HttpMethod.Delete,
            $"{Path}/indexes/{SdkPath.Segment(index)}",
            null,
            SdkJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<InsertDocumentOutcome> InsertAsync(JsonElement document, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, InsertDocumentOutcome>(
            HttpMethod.Post,
            DocumentsPath,
            ElementContent(document),
            SdkJsonContext.Default.StoredDocument,
            static body => body,
            cancellationToken);

    public Task<InsertDocumentOutcome> InsertAsync(JsonObject document, CancellationToken cancellationToken = default) =>
        InsertAsync(ToElement(document), cancellationToken);

    public Task<GetDocumentOutcome> GetAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync(id, [], cancellationToken);

    public Task<GetDocumentOutcome> GetAsync(string id, IEnumerable<string> include, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, GetDocumentOutcome>(
            HttpMethod.Get,
            DocumentPath(id, include),
            null,
            SdkJsonContext.Default.StoredDocument,
            static body => body,
            cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(string id, JsonElement changes, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, UpdateDocumentOutcome>(
            HttpMethod.Patch,
            DocumentPath(id),
            ElementContent(changes),
            SdkJsonContext.Default.StoredDocument,
            static body => body,
            cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, ToElement(changes), cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(string id, JsonElement document, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, UpsertDocumentOutcome>(
            HttpMethod.Put,
            DocumentPath(id),
            ElementContent(document),
            SdkJsonContext.Default.StoredDocument,
            static body => body,
            cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(string id, JsonObject document, CancellationToken cancellationToken = default) =>
        UpsertAsync(id, ToElement(document), cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<DeletedResponse, DeleteDocumentOutcome>(
            HttpMethod.Delete,
            DocumentPath(id),
            null,
            SdkJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public DocumentQuery Query() => new(this);

    public Task<QueryDocumentsOutcome> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendJsonAsync<QueryResponse, QueryDocumentsOutcome>(
            HttpMethod.Post,
            QueryPath,
            SdkTransport.Json(request, SdkJsonContext.Default.QueryRequest),
            SdkJsonContext.Default.QueryResponse,
            static body => body,
            cancellationToken);
    }

    public AggregateBuilder Aggregate() => new(this);

    public Task<AggregateDocumentsOutcome> AggregateAsync(AggregateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendJsonAsync<AggregateResponse, AggregateDocumentsOutcome>(
            HttpMethod.Post,
            $"{Path}/aggregate",
            SdkTransport.Json(request, SdkJsonContext.Default.AggregateRequest),
            SdkJsonContext.Default.AggregateResponse,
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
            SdkJsonContext.Default.QueryResponse,
            static body => body,
            cancellationToken);

    internal string SearchPath => $"{Path}/search";

    internal string QueryPath => $"{Path}/query";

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
        SdkTransport.Json(document, SdkJsonContext.Default.JsonElement);

    internal static ByteArrayContent SearchContent(string query, int limit, int offset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return SdkTransport.Json(new SearchRequest(query, limit, offset), SdkJsonContext.Default.SearchRequest);
    }

    private static JsonElement ToElement(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.SerializeToElement(document, SdkJsonContext.Default.JsonObject);
    }
}
