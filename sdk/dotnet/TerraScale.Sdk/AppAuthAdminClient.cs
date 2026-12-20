namespace TerraScale.Sdk;

public sealed class AppAuthAdminClient
{
    private readonly SdkTransport _transport;
    private readonly string _appPath;

    internal AppAuthAdminClient(SdkTransport transport, string projectId, string app)
    {
        _transport = transport;
        _appPath = $"{ProjectsClient.ProjectPath(projectId)}/apps/{SdkPath.Segment(app)}";
    }

    public Task<ListAppAuthClientsOutcome> ListClientsAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<AppAuthClientInfo>, ListAppAuthClientsOutcome>(
            ClientsPath, SdkWireJsonContext.Default.ItemsResponseAppAuthClientInfo, static body => (ListAppAuthClientsOutcome)body.Items, cancellationToken);

    public Task<AppAuthClientCredentialsOutcome> CreateClientAsync(CreateAppAuthClientRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateAppAuthClientRequest, AppAuthClientCredentials, AppAuthClientCredentialsOutcome>(
            HttpMethod.Post, ClientsPath, request, SdkWireJsonContext.Default.CreateAppAuthClientRequest,
            SdkWireJsonContext.Default.AppAuthClientCredentials, static body => body, cancellationToken);
    }

    public Task<AppAuthClientCredentialsOutcome> CreateClientAsync(
        string name, IReadOnlyList<string> redirectUris, IReadOnlyList<string>? scopes = null, CancellationToken cancellationToken = default) =>
        CreateClientAsync(new CreateAppAuthClientRequest(name, redirectUris, scopes), cancellationToken);

    public Task<AppAuthClientOutcome> GetClientAsync(string clientId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppAuthClientInfo, AppAuthClientOutcome>(
            ClientPath(clientId), SdkWireJsonContext.Default.AppAuthClientInfo, static body => body, cancellationToken);

    public Task<AppAuthClientOutcome> UpdateClientAsync(string clientId, UpdateAppAuthClientRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateAppAuthClientRequest, AppAuthClientInfo, AppAuthClientOutcome>(
            HttpMethod.Patch, ClientPath(clientId), request, SdkWireJsonContext.Default.UpdateAppAuthClientRequest,
            SdkWireJsonContext.Default.AppAuthClientInfo, static body => body, cancellationToken);
    }

    public Task<AppAuthClientCredentialsOutcome> RotateClientSecretAsync(
        string clientId, TimeSpan? previousSecretGrace = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RotateAppAuthClientSecretRequest, AppAuthClientCredentials, AppAuthClientCredentialsOutcome>(
            HttpMethod.Post, $"{ClientPath(clientId)}/rotate-secret",
            new RotateAppAuthClientSecretRequest(previousSecretGrace is { } grace ? (int)Math.Ceiling(grace.TotalSeconds) : null),
            SdkWireJsonContext.Default.RotateAppAuthClientSecretRequest, SdkWireJsonContext.Default.AppAuthClientCredentials,
            static body => body, cancellationToken);

    public Task<DeleteAppAuthClientOutcome> DeleteClientAsync(string clientId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedAppAuthClient, DeleteAppAuthClientOutcome>(
            ClientPath(clientId), SdkWireJsonContext.Default.DeletedAppAuthClient, static body => body, cancellationToken);

    public Task<AppAuthSigningKeysOutcome> ListSigningKeysAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppAuthSigningKeys, AppAuthSigningKeysOutcome>(
            $"{_appPath}/auth/keys", SdkWireJsonContext.Default.AppAuthSigningKeys, static body => body, cancellationToken);

    public Task<AppAuthSigningKeysOutcome> RotateSigningKeyAsync(bool retirePrevious = false, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RotateAppAuthSigningKeyRequest, AppAuthSigningKeys, AppAuthSigningKeysOutcome>(
            HttpMethod.Post, $"{_appPath}/auth/keys/rotate", new RotateAppAuthSigningKeyRequest(retirePrevious),
            SdkWireJsonContext.Default.RotateAppAuthSigningKeyRequest, SdkWireJsonContext.Default.AppAuthSigningKeys,
            static body => body, cancellationToken);

    public Task<AppUserPageOutcome> ListUsersAsync(int limit = 50, string? cursor = null, CancellationToken cancellationToken = default)
    {
        var query = cursor is { Length: > 0 } ? $"?limit={limit}&cursor={Uri.EscapeDataString(cursor)}" : $"?limit={limit}";
        return _transport.GetAsync<AppUserPage, AppUserPageOutcome>(
            $"{_appPath}/users{query}", SdkWireJsonContext.Default.AppUserPage, static body => body, cancellationToken);
    }

    public Task<AppUserOutcome> GetUserAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppUserRecord, AppUserOutcome>(
            UserPath(userId), SdkWireJsonContext.Default.AppUserRecord, static body => body, cancellationToken);

    public Task<AppUserOutcome> DisableUserAsync(string userId, CancellationToken cancellationToken = default) => UserActionAsync(userId, "disable", cancellationToken);

    public Task<AppUserOutcome> EnableUserAsync(string userId, CancellationToken cancellationToken = default) => UserActionAsync(userId, "enable", cancellationToken);

    public Task<AppUserOutcome> RevokeUserSessionsAsync(string userId, CancellationToken cancellationToken = default) =>
        UserActionAsync(userId, "revoke-sessions", cancellationToken);

    public Task<AppUserSessionListOutcome> ListUserSessionsAsync(string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppUserSessionList, AppUserSessionListOutcome>(
            $"{UserPath(userId)}/sessions", SdkWireJsonContext.Default.AppUserSessionList, static body => body, cancellationToken);

    public Task<AppUserSessionOutcome> GetUserSessionAsync(string userId, string sid, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AppUserSession, AppUserSessionOutcome>(
            $"{UserPath(userId)}/sessions/{SdkPath.Segment(sid)}", SdkWireJsonContext.Default.AppUserSession, static body => body, cancellationToken);

    private Task<AppUserOutcome> UserActionAsync(string userId, string action, CancellationToken cancellationToken) =>
        _transport.PostEmptyAsync<AppUserRecord, AppUserOutcome>(
            $"{UserPath(userId)}/{action}", SdkWireJsonContext.Default.AppUserRecord, static body => body, cancellationToken);

    private string ClientsPath => $"{_appPath}/auth/clients";

    private string ClientPath(string clientId) => $"{ClientsPath}/{SdkPath.Segment(clientId)}";

    private string UserPath(string userId) => $"{_appPath}/users/{SdkPath.Segment(userId)}";
}
