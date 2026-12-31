using System.Globalization;

namespace TerraScale;

public sealed partial class ProjectsClient
{
    private readonly SdkTransport _transport;

    internal ProjectsClient(SdkTransport transport) => _transport = transport;

    public Task<ListProjectsOutcome> ListAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ProjectInfo>, ListProjectsOutcome>("projects", SdkWireJsonContext.Default.ItemsResponseProjectInfo, static body => body.Items, cancellationToken);

    public Task<CreateProjectOutcome> CreateAsync(string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CreateProjectRequest, ProjectInfo, CreateProjectOutcome>(
            HttpMethod.Post,
            "projects",
            new CreateProjectRequest(name),
            SdkWireJsonContext.Default.CreateProjectRequest,
            SdkWireJsonContext.Default.ProjectInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteProjectOutcome> DeleteAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteProjectOutcome>(ProjectPath(projectId), SdkWireJsonContext.Default.DeletedResponse, static body => body, cancellationToken);

    public Task<ListApiKeysOutcome> ListApiKeysAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ApiKeyInfo>, ListApiKeysOutcome>(
            $"{ProjectPath(projectId)}/keys",
            SdkWireJsonContext.Default.ItemsResponseApiKeyInfo,
            static body => body.Items,
            cancellationToken);

    public Task<CreateApiKeyOutcome> CreateApiKeyAsync(string projectId, string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CreateApiKeyRequest, CreatedApiKeyResponse, CreateApiKeyOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/keys",
            new CreateApiKeyRequest(name),
            SdkWireJsonContext.Default.CreateApiKeyRequest,
            SdkWireJsonContext.Default.CreatedApiKeyResponse,
            static body => body,
            cancellationToken);

    public Task<RevokeApiKeyOutcome> RevokeApiKeyAsync(string projectId, string keyId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, RevokeApiKeyOutcome>(
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}",
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<ListDatabasesOutcome> ListDatabasesAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<DatabaseInfo>, ListDatabasesOutcome>(
            $"{ProjectPath(projectId)}/databases",
            SdkWireJsonContext.Default.ItemsResponseDatabaseInfo,
            static body => body.Items,
            cancellationToken);

    public Task<CreateDatabaseOutcome> CreateDatabaseAsync(string projectId, string name, CancellationToken cancellationToken = default) =>
        CreateDatabaseAsync(projectId, new CreateDatabaseRequest(name), cancellationToken);

    public Task<CreateDatabaseOutcome> CreateDatabaseAsync(
        string projectId,
        string name,
        IReadOnlyList<string>? regions,
        CancellationToken cancellationToken = default) =>
        CreateDatabaseAsync(projectId, new CreateDatabaseRequest(name) { Regions = regions }, cancellationToken);

    public Task<CreateDatabaseOutcome> CreateDatabaseAsync(
        string projectId,
        CreateDatabaseRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateDatabaseRequest, DatabaseInfo, CreateDatabaseOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/databases",
            request,
            SdkWireJsonContext.Default.CreateDatabaseRequest,
            SdkWireJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);
    }

    public Task<UpdateDatabaseOutcome> SetDatabaseConsistencyAsync(string projectId, string database, string consistency, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<UpdateDatabaseRequest, DatabaseInfo, UpdateDatabaseOutcome>(
            HttpMethod.Patch,
            $"{ProjectPath(projectId)}/databases/{SdkPath.Segment(database)}",
            new UpdateDatabaseRequest(consistency),
            SdkWireJsonContext.Default.UpdateDatabaseRequest,
            SdkWireJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);

    public Task<CreateDatabaseOutcome> ForkDatabaseAsync(string projectId, string source, ForkDatabaseRequest request, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ForkDatabaseRequest, DatabaseInfo, CreateDatabaseOutcome>(
            HttpMethod.Post, $"{ProjectPath(projectId)}/databases/{SdkPath.Segment(source)}/fork", request,
            SdkWireJsonContext.Default.ForkDatabaseRequest, SdkWireJsonContext.Default.DatabaseInfo, static body => body, cancellationToken);

    public Task<DeleteDatabaseOutcome> DeleteDatabaseAsync(string projectId, string database, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteDatabaseOutcome>(
            $"{ProjectPath(projectId)}/databases/{SdkPath.Segment(database)}",
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<ProjectInfo>> ListAsync(PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ProjectInfo>, ListPageOutcome<ProjectInfo>>(
            WithPage("projects", page),
            SdkWireJsonContext.Default.ItemsResponseProjectInfo,
            static body => body.ToPage(),
            cancellationToken);

    public Task<GetProjectOutcome> GetProjectAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectInfo, GetProjectOutcome>(ProjectPath(projectId), SdkWireJsonContext.Default.ProjectInfo, static body => body, cancellationToken);

    public Task<UpdateProjectOutcome> UpdateProjectAsync(string projectId, string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<UpdateProjectRequest, ProjectInfo, UpdateProjectOutcome>(
            HttpMethod.Patch,
            ProjectPath(projectId),
            new UpdateProjectRequest(name),
            SdkWireJsonContext.Default.UpdateProjectRequest,
            SdkWireJsonContext.Default.ProjectInfo,
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<ApiKeyInfo>> ListApiKeysAsync(string projectId, PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ApiKeyInfo>, ListPageOutcome<ApiKeyInfo>>(
            WithPage($"{ProjectPath(projectId)}/keys", page),
            SdkWireJsonContext.Default.ItemsResponseApiKeyInfo,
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
            SdkWireJsonContext.Default.CreateApiKeyRequest,
            SdkWireJsonContext.Default.CreatedApiKeyResponse,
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

    public Task<UpdateApiKeyOutcome> UpdateApiKeyAsync(
        string projectId,
        string keyId,
        UpdateApiKeyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateApiKeyRequest, ApiKeyInfo, UpdateApiKeyOutcome>(
            HttpMethod.Patch,
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}",
            request,
            SdkWireJsonContext.Default.UpdateApiKeyRequest,
            SdkWireJsonContext.Default.ApiKeyInfo,
            static body => body,
            cancellationToken);
    }

    public Task<ListKeyTenantsOutcome> ListKeyTenantsAsync(string projectId, string keyId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<KeyTenantReachResponse, ListKeyTenantsOutcome>(
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}/tenants",
            SdkWireJsonContext.Default.KeyTenantReachResponse,
            static body => body,
            cancellationToken);

    public Task<IssueTenantTokenOutcome> IssueTenantTokenAsync(
        string projectId,
        IssueTenantTokenRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<IssueTenantTokenRequest, TenantTokenResponse, IssueTenantTokenOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/tenant-tokens",
            request,
            SdkWireJsonContext.Default.IssueTenantTokenRequest,
            SdkWireJsonContext.Default.TenantTokenResponse,
            static body => body,
            cancellationToken);
    }

    public Task<CurrentKeyOutcome> GetCurrentKeyAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<CurrentKeyInfo, CurrentKeyOutcome>(
            "auth/key",
            SdkWireJsonContext.Default.CurrentKeyInfo,
            static body => body,
            cancellationToken);

    public Task<RotateApiKeyOutcome> RotateApiKeyAsync(string projectId, string keyId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<CreatedApiKeyResponse, RotateApiKeyOutcome>(
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}/rotate",
            SdkWireJsonContext.Default.CreatedApiKeyResponse,
            static body => body,
            cancellationToken);

    public Task<AddFunctionsAccessOutcome> AddFunctionsAccessAsync(string projectId, string keyId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<ApiKeyInfo, AddFunctionsAccessOutcome>(
            $"{ProjectPath(projectId)}/keys/{SdkPath.Segment(keyId)}/functions-access",
            SdkWireJsonContext.Default.ApiKeyInfo,
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<DatabaseInfo>> ListDatabasesAsync(string projectId, PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<DatabaseInfo>, ListPageOutcome<DatabaseInfo>>(
            WithPage($"{ProjectPath(projectId)}/databases", page),
            SdkWireJsonContext.Default.ItemsResponseDatabaseInfo,
            static body => body.ToPage(),
            cancellationToken);

    public Task<GetDatabaseOutcome> GetDatabaseAsync(string projectId, string database, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DatabaseDetails, GetDatabaseOutcome>(
            $"{ProjectPath(projectId)}/databases/{SdkPath.Segment(database)}",
            SdkWireJsonContext.Default.DatabaseDetails,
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
