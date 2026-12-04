namespace TerraScale.Sdk;

public readonly record struct ProjectNotFound(string Message);

public readonly record struct ProjectNameTaken(string Message);

public readonly record struct ApiKeyNotFound(string Message);

public readonly record struct DatabaseNotFound(string Message);

public readonly record struct DatabaseNameTaken(string Message);

public readonly union ListProjectsOutcome(
    IReadOnlyList<ProjectInfo>,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListProjectsOutcome>
{
    static ListProjectsOutcome ISdkOutcome<ListProjectsOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static ListProjectsOutcome ISdkOutcome<ListProjectsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListProjectsOutcome ISdkOutcome<ListProjectsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListProjectsOutcome ISdkOutcome<ListProjectsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListProjectsOutcome ISdkOutcome<ListProjectsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateProjectOutcome(
    ProjectInfo,
    ValidationFailed,
    ProjectNameTaken,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateProjectOutcome>
{
    static CreateProjectOutcome ISdkOutcome<CreateProjectOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "validation_error" => new ValidationFailed(error.Message),
        "conflict" => new ProjectNameTaken(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateProjectOutcome ISdkOutcome<CreateProjectOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateProjectOutcome ISdkOutcome<CreateProjectOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateProjectOutcome ISdkOutcome<CreateProjectOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateProjectOutcome ISdkOutcome<CreateProjectOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DeleteProjectOutcome(
    DeletedResponse,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DeleteProjectOutcome>
{
    static DeleteProjectOutcome ISdkOutcome<DeleteProjectOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DeleteProjectOutcome ISdkOutcome<DeleteProjectOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DeleteProjectOutcome ISdkOutcome<DeleteProjectOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DeleteProjectOutcome ISdkOutcome<DeleteProjectOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DeleteProjectOutcome ISdkOutcome<DeleteProjectOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union ListApiKeysOutcome(
    IReadOnlyList<ApiKeyInfo>,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListApiKeysOutcome>
{
    static ListApiKeysOutcome ISdkOutcome<ListApiKeysOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static ListApiKeysOutcome ISdkOutcome<ListApiKeysOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListApiKeysOutcome ISdkOutcome<ListApiKeysOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListApiKeysOutcome ISdkOutcome<ListApiKeysOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListApiKeysOutcome ISdkOutcome<ListApiKeysOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateApiKeyOutcome(
    CreatedApiKeyResponse,
    ValidationFailed,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateApiKeyOutcome>
{
    static CreateApiKeyOutcome ISdkOutcome<CreateApiKeyOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "validation_error" => new ValidationFailed(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateApiKeyOutcome ISdkOutcome<CreateApiKeyOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateApiKeyOutcome ISdkOutcome<CreateApiKeyOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateApiKeyOutcome ISdkOutcome<CreateApiKeyOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateApiKeyOutcome ISdkOutcome<CreateApiKeyOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union RevokeApiKeyOutcome(
    DeletedResponse,
    ApiKeyNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<RevokeApiKeyOutcome>
{
    static RevokeApiKeyOutcome ISdkOutcome<RevokeApiKeyOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "key_not_found" => new ApiKeyNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static RevokeApiKeyOutcome ISdkOutcome<RevokeApiKeyOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static RevokeApiKeyOutcome ISdkOutcome<RevokeApiKeyOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static RevokeApiKeyOutcome ISdkOutcome<RevokeApiKeyOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static RevokeApiKeyOutcome ISdkOutcome<RevokeApiKeyOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union ListDatabasesOutcome(
    IReadOnlyList<DatabaseInfo>,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListDatabasesOutcome>
{
    static ListDatabasesOutcome ISdkOutcome<ListDatabasesOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static ListDatabasesOutcome ISdkOutcome<ListDatabasesOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListDatabasesOutcome ISdkOutcome<ListDatabasesOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListDatabasesOutcome ISdkOutcome<ListDatabasesOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListDatabasesOutcome ISdkOutcome<ListDatabasesOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateDatabaseOutcome(
    DatabaseInfo,
    ValidationFailed,
    DatabaseNameTaken,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateDatabaseOutcome>
{
    static CreateDatabaseOutcome ISdkOutcome<CreateDatabaseOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "validation_error" => new ValidationFailed(error.Message),
        "conflict" => new DatabaseNameTaken(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateDatabaseOutcome ISdkOutcome<CreateDatabaseOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateDatabaseOutcome ISdkOutcome<CreateDatabaseOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateDatabaseOutcome ISdkOutcome<CreateDatabaseOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateDatabaseOutcome ISdkOutcome<CreateDatabaseOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DeleteDatabaseOutcome(
    DeletedResponse,
    DatabaseNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DeleteDatabaseOutcome>
{
    static DeleteDatabaseOutcome ISdkOutcome<DeleteDatabaseOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "database_not_found" => new DatabaseNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DeleteDatabaseOutcome ISdkOutcome<DeleteDatabaseOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DeleteDatabaseOutcome ISdkOutcome<DeleteDatabaseOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DeleteDatabaseOutcome ISdkOutcome<DeleteDatabaseOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DeleteDatabaseOutcome ISdkOutcome<DeleteDatabaseOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class ProjectsClient
{
    private readonly SdkTransport _transport;

    internal ProjectsClient(SdkTransport transport) => _transport = transport;

    public Task<ListProjectsOutcome> ListAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<ProjectListResponse, ListProjectsOutcome>(
            HttpMethod.Get,
            "projects",
            null,
            SdkJsonContext.Default.ProjectListResponse,
            static body => body.Items,
            cancellationToken);

    public Task<CreateProjectOutcome> CreateAsync(string name, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<ProjectInfo, CreateProjectOutcome>(
            HttpMethod.Post,
            "projects",
            SdkTransport.Json(new CreateProjectRequest(name), SdkJsonContext.Default.CreateProjectRequest),
            SdkJsonContext.Default.ProjectInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteProjectOutcome> DeleteAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DeletedResponse, DeleteProjectOutcome>(
            HttpMethod.Delete,
            ProjectPath(projectId),
            null,
            SdkJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<ListApiKeysOutcome> ListApiKeysAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<ApiKeyListResponse, ListApiKeysOutcome>(
            HttpMethod.Get,
            $"{ProjectPath(projectId)}/keys",
            null,
            SdkJsonContext.Default.ApiKeyListResponse,
            static body => body.Items,
            cancellationToken);

    public Task<CreateApiKeyOutcome> CreateApiKeyAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<CreatedApiKeyResponse, CreateApiKeyOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/keys",
            SdkTransport.Json(new CreateApiKeyRequest(name), SdkJsonContext.Default.CreateApiKeyRequest),
            SdkJsonContext.Default.CreatedApiKeyResponse,
            static body => body,
            cancellationToken);

    public Task<RevokeApiKeyOutcome> RevokeApiKeyAsync(
        string projectId,
        string keyId,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DeletedResponse, RevokeApiKeyOutcome>(
            HttpMethod.Delete,
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}",
            null,
            SdkJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<ListDatabasesOutcome> ListDatabasesAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DatabaseListResponse, ListDatabasesOutcome>(
            HttpMethod.Get,
            $"{ProjectPath(projectId)}/databases",
            null,
            SdkJsonContext.Default.DatabaseListResponse,
            static body => body.Items,
            cancellationToken);

    public Task<CreateDatabaseOutcome> CreateDatabaseAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DatabaseInfo, CreateDatabaseOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/databases",
            SdkTransport.Json(new CreateDatabaseRequest(name), SdkJsonContext.Default.CreateDatabaseRequest),
            SdkJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteDatabaseOutcome> DeleteDatabaseAsync(
        string projectId,
        string database,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DeletedResponse, DeleteDatabaseOutcome>(
            HttpMethod.Delete,
            $"{ProjectPath(projectId)}/databases/{SdkPath.Segment(database)}",
            null,
            SdkJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    private static string ProjectPath(string projectId) => $"projects/{SdkPath.Segment(projectId)}";
}
