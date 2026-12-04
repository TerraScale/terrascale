using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public readonly record struct CollectionNotFound(string Message);

public readonly record struct CollectionAlreadyExists(string Message);

public readonly record struct DocumentNotFound(string Message);

public readonly record struct UniqueViolation(string Message);

public readonly record struct ForeignKeyViolation(string Message);

public readonly union ListCollectionsOutcome(
    IReadOnlyList<CollectionDefinition>,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListCollectionsOutcome>
{
    static ListCollectionsOutcome ISdkOutcome<ListCollectionsOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static ListCollectionsOutcome ISdkOutcome<ListCollectionsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListCollectionsOutcome ISdkOutcome<ListCollectionsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListCollectionsOutcome ISdkOutcome<ListCollectionsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListCollectionsOutcome ISdkOutcome<ListCollectionsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateCollectionOutcome(
    CollectionDefinition,
    CollectionAlreadyExists,
    ValidationFailed,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateCollectionOutcome>
{
    static CreateCollectionOutcome ISdkOutcome<CreateCollectionOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_exists" => new CollectionAlreadyExists(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateCollectionOutcome ISdkOutcome<CreateCollectionOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateCollectionOutcome ISdkOutcome<CreateCollectionOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateCollectionOutcome ISdkOutcome<CreateCollectionOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateCollectionOutcome ISdkOutcome<CreateCollectionOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetCollectionOutcome(
    CollectionDefinition,
    CollectionNotFound,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetCollectionOutcome>
{
    static GetCollectionOutcome ISdkOutcome<GetCollectionOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static GetCollectionOutcome ISdkOutcome<GetCollectionOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetCollectionOutcome ISdkOutcome<GetCollectionOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetCollectionOutcome ISdkOutcome<GetCollectionOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetCollectionOutcome ISdkOutcome<GetCollectionOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DropCollectionOutcome(
    DeletedResponse,
    CollectionNotFound,
    ForeignKeyViolation,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DropCollectionOutcome>
{
    static DropCollectionOutcome ISdkOutcome<DropCollectionOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "collection_not_found" => new CollectionNotFound(error.Message),
        "foreign_key_violation" => new ForeignKeyViolation(error.Message),
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DropCollectionOutcome ISdkOutcome<DropCollectionOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DropCollectionOutcome ISdkOutcome<DropCollectionOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DropCollectionOutcome ISdkOutcome<DropCollectionOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DropCollectionOutcome ISdkOutcome<DropCollectionOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CommitTransactionOutcome(
    TransactionResponse,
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
    UnexpectedResponse) : ISdkOutcome<CommitTransactionOutcome>
{
    static CommitTransactionOutcome ISdkOutcome<CommitTransactionOutcome>.FromError(SdkErrorReply error) => error.Code switch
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

    static CommitTransactionOutcome ISdkOutcome<CommitTransactionOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CommitTransactionOutcome ISdkOutcome<CommitTransactionOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CommitTransactionOutcome ISdkOutcome<CommitTransactionOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CommitTransactionOutcome ISdkOutcome<CommitTransactionOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class DatabaseClient
{
    internal DatabaseClient(SdkTransport transport, string projectId, string name)
    {
        Transport = transport;
        ProjectId = projectId;
        Name = name;
        Path = $"projects/{SdkPath.Segment(projectId)}/databases/{SdkPath.Segment(name)}";
    }

    public string ProjectId { get; }

    public string Name { get; }

    internal SdkTransport Transport { get; }

    internal string Path { get; }

    public CollectionClient Collection(string name) => new(this, name);

    public CollectionClient<T> Collection<T>(string name) => Collection(name, SdkJson.TypeInfo<T>());

    public CollectionClient<T> Collection<T>(string name, JsonTypeInfo<T> jsonTypeInfo) => new(new CollectionClient(this, name), jsonTypeInfo);

    public TransactionBuilder Transaction() => new(this);

    public Task<ListCollectionsOutcome> ListCollectionsAsync(CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<CollectionListResponse, ListCollectionsOutcome>(
            HttpMethod.Get,
            $"{Path}/collections",
            null,
            SdkJson.TypeInfo<CollectionListResponse>(),
            static body => body.Items,
            cancellationToken);

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        CreateCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendJsonAsync<CollectionDefinition, CreateCollectionOutcome>(
            HttpMethod.Post,
            $"{Path}/collections",
            SdkTransport.Json(request, SdkJson.TypeInfo<CreateCollectionRequest>()),
            SdkJson.TypeInfo<CollectionDefinition>(),
            static body => body,
            cancellationToken);
    }

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        string name,
        CollectionSchemaBuilder schema,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return CreateCollectionAsync(schema.Build(name), cancellationToken);
    }

    public Task<GetCollectionOutcome> GetCollectionAsync(string name, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<CollectionDefinition, GetCollectionOutcome>(
            HttpMethod.Get,
            CollectionPath(name),
            null,
            SdkJson.TypeInfo<CollectionDefinition>(),
            static body => body,
            cancellationToken);

    public Task<DropCollectionOutcome> DropCollectionAsync(string name, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<DeletedResponse, DropCollectionOutcome>(
            HttpMethod.Delete,
            CollectionPath(name),
            null,
            SdkJson.TypeInfo<DeletedResponse>(),
            static body => body,
            cancellationToken);

    public Task<CommitTransactionOutcome> CommitTransactionAsync(
        TransactionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendJsonAsync<TransactionResponse, CommitTransactionOutcome>(
            HttpMethod.Post,
            $"{Path}/transactions",
            SdkTransport.Json(request, SdkJson.TypeInfo<TransactionRequest>()),
            SdkJson.TypeInfo<TransactionResponse>(),
            static body => body,
            cancellationToken);
    }

    internal string CollectionPath(string name) => $"{Path}/collections/{SdkPath.Segment(name)}";
}
