using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public readonly union InsertTypedDocumentOutcome<T>(
    TypedDocument<T>,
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
    UnexpectedResponse) : ISdkOutcome<InsertTypedDocumentOutcome<T>>
{
    static InsertTypedDocumentOutcome<T> ISdkOutcome<InsertTypedDocumentOutcome<T>>.FromError(SdkErrorReply error) => error.Code switch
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

    static InsertTypedDocumentOutcome<T> ISdkOutcome<InsertTypedDocumentOutcome<T>>.FromServerFailure(ServerFailure failure) => failure;

    static InsertTypedDocumentOutcome<T> ISdkOutcome<InsertTypedDocumentOutcome<T>>.FromTransportFailure(TransportFailure failure) => failure;

    static InsertTypedDocumentOutcome<T> ISdkOutcome<InsertTypedDocumentOutcome<T>>.FromTimeout(RequestTimedOut timeout) => timeout;

    static InsertTypedDocumentOutcome<T> ISdkOutcome<InsertTypedDocumentOutcome<T>>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetTypedDocumentOutcome<T>(
    TypedDocument<T>,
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
    UnexpectedResponse) : ISdkOutcome<GetTypedDocumentOutcome<T>>
{
    static GetTypedDocumentOutcome<T> ISdkOutcome<GetTypedDocumentOutcome<T>>.FromError(SdkErrorReply error) => error.Code switch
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

    static GetTypedDocumentOutcome<T> ISdkOutcome<GetTypedDocumentOutcome<T>>.FromServerFailure(ServerFailure failure) => failure;

    static GetTypedDocumentOutcome<T> ISdkOutcome<GetTypedDocumentOutcome<T>>.FromTransportFailure(TransportFailure failure) => failure;

    static GetTypedDocumentOutcome<T> ISdkOutcome<GetTypedDocumentOutcome<T>>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetTypedDocumentOutcome<T> ISdkOutcome<GetTypedDocumentOutcome<T>>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union UpdateTypedDocumentOutcome<T>(
    TypedDocument<T>,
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
    UnexpectedResponse) : ISdkOutcome<UpdateTypedDocumentOutcome<T>>
{
    static UpdateTypedDocumentOutcome<T> ISdkOutcome<UpdateTypedDocumentOutcome<T>>.FromError(SdkErrorReply error) => error.Code switch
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

    static UpdateTypedDocumentOutcome<T> ISdkOutcome<UpdateTypedDocumentOutcome<T>>.FromServerFailure(ServerFailure failure) => failure;

    static UpdateTypedDocumentOutcome<T> ISdkOutcome<UpdateTypedDocumentOutcome<T>>.FromTransportFailure(TransportFailure failure) => failure;

    static UpdateTypedDocumentOutcome<T> ISdkOutcome<UpdateTypedDocumentOutcome<T>>.FromTimeout(RequestTimedOut timeout) => timeout;

    static UpdateTypedDocumentOutcome<T> ISdkOutcome<UpdateTypedDocumentOutcome<T>>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union UpsertTypedDocumentOutcome<T>(
    TypedDocument<T>,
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
    UnexpectedResponse) : ISdkOutcome<UpsertTypedDocumentOutcome<T>>
{
    static UpsertTypedDocumentOutcome<T> ISdkOutcome<UpsertTypedDocumentOutcome<T>>.FromError(SdkErrorReply error) => error.Code switch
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

    static UpsertTypedDocumentOutcome<T> ISdkOutcome<UpsertTypedDocumentOutcome<T>>.FromServerFailure(ServerFailure failure) => failure;

    static UpsertTypedDocumentOutcome<T> ISdkOutcome<UpsertTypedDocumentOutcome<T>>.FromTransportFailure(TransportFailure failure) => failure;

    static UpsertTypedDocumentOutcome<T> ISdkOutcome<UpsertTypedDocumentOutcome<T>>.FromTimeout(RequestTimedOut timeout) => timeout;

    static UpsertTypedDocumentOutcome<T> ISdkOutcome<UpsertTypedDocumentOutcome<T>>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union QueryTypedDocumentsOutcome<T>(
    TypedQueryPage<T>,
    CollectionNotFound,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<QueryTypedDocumentsOutcome<T>>
{
    static QueryTypedDocumentsOutcome<T> ISdkOutcome<QueryTypedDocumentsOutcome<T>>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static QueryTypedDocumentsOutcome<T> ISdkOutcome<QueryTypedDocumentsOutcome<T>>.FromServerFailure(ServerFailure failure) => failure;

    static QueryTypedDocumentsOutcome<T> ISdkOutcome<QueryTypedDocumentsOutcome<T>>.FromTransportFailure(TransportFailure failure) => failure;

    static QueryTypedDocumentsOutcome<T> ISdkOutcome<QueryTypedDocumentsOutcome<T>>.FromTimeout(RequestTimedOut timeout) => timeout;

    static QueryTypedDocumentsOutcome<T> ISdkOutcome<QueryTypedDocumentsOutcome<T>>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union SearchTypedDocumentsOutcome<T>(
    TypedQueryPage<T>,
    CollectionNotFound,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<SearchTypedDocumentsOutcome<T>>
{
    static SearchTypedDocumentsOutcome<T> ISdkOutcome<SearchTypedDocumentsOutcome<T>>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static SearchTypedDocumentsOutcome<T> ISdkOutcome<SearchTypedDocumentsOutcome<T>>.FromServerFailure(ServerFailure failure) => failure;

    static SearchTypedDocumentsOutcome<T> ISdkOutcome<SearchTypedDocumentsOutcome<T>>.FromTransportFailure(TransportFailure failure) => failure;

    static SearchTypedDocumentsOutcome<T> ISdkOutcome<SearchTypedDocumentsOutcome<T>>.FromTimeout(RequestTimedOut timeout) => timeout;

    static SearchTypedDocumentsOutcome<T> ISdkOutcome<SearchTypedDocumentsOutcome<T>>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class CollectionClient<T>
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
            SdkJsonContext.Default.StoredDocument,
            stored => SdkTransport.ReadTypedDocument<T, InsertTypedDocumentOutcome<T>>(stored, _typeInfo, static typed => typed),
            cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(string id, CancellationToken cancellationToken = default) =>
        GetAsync(id, [], cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(
        string id,
        IEnumerable<string> include,
        CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, GetTypedDocumentOutcome<T>>(
            HttpMethod.Get,
            Untyped.DocumentPath(id, include),
            null,
            SdkJsonContext.Default.StoredDocument,
            stored => SdkTransport.ReadTypedDocument<T, GetTypedDocumentOutcome<T>>(stored, _typeInfo, static typed => typed),
            cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(string id, T document, CancellationToken cancellationToken = default) =>
        SendUpdateAsync(id, SdkTransport.Json(document, _typeInfo), cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(string id, JsonObject changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return SendUpdateAsync(id, SdkTransport.Json(changes, SdkJsonContext.Default.JsonObject), cancellationToken);
    }

    public Task<UpsertTypedDocumentOutcome<T>> UpsertAsync(string id, T document, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<StoredDocument, UpsertTypedDocumentOutcome<T>>(
            HttpMethod.Put,
            Untyped.DocumentPath(id),
            SdkTransport.Json(document, _typeInfo),
            SdkJsonContext.Default.StoredDocument,
            stored => SdkTransport.ReadTypedDocument<T, UpsertTypedDocumentOutcome<T>>(stored, _typeInfo, static typed => typed),
            cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        Untyped.DeleteAsync(id, cancellationToken);

    public DocumentQuery<T> Query() => new(this);

    public Task<QueryTypedDocumentsOutcome<T>> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendJsonAsync<QueryResponse, QueryTypedDocumentsOutcome<T>>(
            HttpMethod.Post,
            Untyped.QueryPath,
            SdkTransport.Json(request, SdkJsonContext.Default.QueryRequest),
            SdkJsonContext.Default.QueryResponse,
            response => SdkTransport.ReadTypedQuery<T, QueryTypedDocumentsOutcome<T>>(response, _typeInfo, static result => result),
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
            SdkJsonContext.Default.QueryResponse,
            response => SdkTransport.ReadTypedQuery<T, SearchTypedDocumentsOutcome<T>>(response, _typeInfo, static result => result),
            cancellationToken);

    private Task<UpdateTypedDocumentOutcome<T>> SendUpdateAsync(string id, HttpContent content, CancellationToken cancellationToken) =>
        Transport.SendJsonAsync<StoredDocument, UpdateTypedDocumentOutcome<T>>(
            HttpMethod.Patch,
            Untyped.DocumentPath(id),
            content,
            SdkJsonContext.Default.StoredDocument,
            stored => SdkTransport.ReadTypedDocument<T, UpdateTypedDocumentOutcome<T>>(stored, _typeInfo, static typed => typed),
            cancellationToken);
}
