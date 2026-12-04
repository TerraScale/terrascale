using System.Globalization;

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

    public Task<ListPageOutcome<ProjectInfo>> ListAsync(PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ProjectInfo>, ListPageOutcome<ProjectInfo>>(
            WithPage("projects", page),
            static body => body.ToPage(),
            cancellationToken);

    public Task<GetProjectOutcome> GetProjectAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectInfo, GetProjectOutcome>(ProjectPath(projectId), static body => body, cancellationToken);

    public Task<UpdateProjectOutcome> UpdateProjectAsync(string projectId, string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<UpdateProjectRequest, ProjectInfo, UpdateProjectOutcome>(
            HttpMethod.Patch,
            ProjectPath(projectId),
            new UpdateProjectRequest(name),
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<ApiKeyInfo>> ListApiKeysAsync(string projectId, PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ApiKeyInfo>, ListPageOutcome<ApiKeyInfo>>(
            WithPage($"{ProjectPath(projectId)}/keys", page),
            static body => body.ToPage(),
            cancellationToken);

    public Task<CreateApiKeyOutcome> CreateApiKeyAsync(
        string projectId,
        CreateApiKeyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateApiKeyRequest, CreatedApiKeyResponse, CreateApiKeyOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/keys",
            request,
            static body => body,
            cancellationToken);
    }

    public Task<CreateApiKeyOutcome> CreateApiKeyAsync(
        string projectId,
        string name,
        IReadOnlyList<string>? scopes,
        DateTimeOffset? expiresAt = null,
        CancellationToken cancellationToken = default) =>
        CreateApiKeyAsync(projectId, new CreateApiKeyRequest(name) { Scopes = scopes, ExpiresAt = expiresAt }, cancellationToken);

    public Task<RotateApiKeyOutcome> RotateApiKeyAsync(string projectId, string keyId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<CreatedApiKeyResponse, RotateApiKeyOutcome>(
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}/rotate",
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<DatabaseInfo>> ListDatabasesAsync(string projectId, PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<DatabaseInfo>, ListPageOutcome<DatabaseInfo>>(
            WithPage($"{ProjectPath(projectId)}/databases", page),
            static body => body.ToPage(),
            cancellationToken);

    public Task<GetDatabaseOutcome> GetDatabaseAsync(string projectId, string database, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DatabaseDetails, GetDatabaseOutcome>(
            $"{ProjectPath(projectId)}/databases/{SdkPath.Segment(database)}",
            static body => body,
            cancellationToken);

    public Task<SubscribeChangesOutcome> SubscribeAsync(
        string projectId,
        SubscribeOptions? options = null,
        CancellationToken cancellationToken = default) =>
        ChangeSubscription.SubscribeAsync(
            _transport,
            new ChangeStreamScope($"{ProjectPath(projectId)}/events", projectId, null, null, Resumable: false),
            options,
            cancellationToken);

    internal static string ProjectPath(string projectId) => $"projects/{SdkPath.Segment(projectId)}";

    internal static string WithPage(string path, PageOptions page, params ReadOnlySpan<(string Name, string? Value)> extra)
    {
        var parameters = new List<(string Name, string? Value)>(extra.Length + 2)
        {
            ("limit", page.Limit?.ToString(CultureInfo.InvariantCulture)),
            ("cursor", page.Cursor),
        };
        foreach (var parameter in extra)
        {
            parameters.Add(parameter);
        }
        return SdkPath.WithQuery(path, [.. parameters]);
    }
}
