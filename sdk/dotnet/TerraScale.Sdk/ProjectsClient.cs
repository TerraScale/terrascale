namespace TerraScale.Sdk;

public sealed class ProjectsClient
{
    private readonly SdkTransport _transport;

    internal ProjectsClient(SdkTransport transport) => _transport = transport;

    public Task<ListProjectsOutcome> ListAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ProjectInfo>, ListProjectsOutcome>("projects", static body => body.Items, cancellationToken);

    public Task<CreateProjectOutcome> CreateAsync(string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CreateProjectRequest, ProjectInfo, CreateProjectOutcome>(
            HttpMethod.Post,
            "projects",
            new CreateProjectRequest(name),
            static body => body,
            cancellationToken);

    public Task<DeleteProjectOutcome> DeleteAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteProjectOutcome>(ProjectPath(projectId), static body => body, cancellationToken);

    public Task<ListApiKeysOutcome> ListApiKeysAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ApiKeyInfo>, ListApiKeysOutcome>(
            $"{ProjectPath(projectId)}/keys",
            static body => body.Items,
            cancellationToken);

    public Task<CreateApiKeyOutcome> CreateApiKeyAsync(string projectId, string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CreateApiKeyRequest, CreatedApiKeyResponse, CreateApiKeyOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/keys",
            new CreateApiKeyRequest(name),
            static body => body,
            cancellationToken);

    public Task<RevokeApiKeyOutcome> RevokeApiKeyAsync(string projectId, string keyId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, RevokeApiKeyOutcome>(
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}",
            static body => body,
            cancellationToken);

    public Task<ListDatabasesOutcome> ListDatabasesAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<DatabaseInfo>, ListDatabasesOutcome>(
            $"{ProjectPath(projectId)}/databases",
            static body => body.Items,
            cancellationToken);

    public Task<CreateDatabaseOutcome> CreateDatabaseAsync(string projectId, string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CreateDatabaseRequest, DatabaseInfo, CreateDatabaseOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/databases",
            new CreateDatabaseRequest(name),
            static body => body,
            cancellationToken);

    public Task<DeleteDatabaseOutcome> DeleteDatabaseAsync(string projectId, string database, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteDatabaseOutcome>(
            $"{ProjectPath(projectId)}/databases/{SdkPath.Segment(database)}",
            static body => body,
            cancellationToken);

    internal static string ProjectPath(string projectId) => $"projects/{SdkPath.Segment(projectId)}";
}
