namespace TerraScale.Sdk;

public sealed class OAuthClientsClient
{
    private readonly SdkTransport _transport;

    internal OAuthClientsClient(SdkTransport transport) => _transport = transport;

    public Task<CreateOAuthClientOutcome> CreateOAuthClientAsync(
        string projectId,
        CreateOAuthClientRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateOAuthClientRequest, CreatedOAuthClientResponse, CreateOAuthClientOutcome>(
            HttpMethod.Post,
            ClientsPath(projectId),
            request,
            SdkWireJsonContext.Default.CreateOAuthClientRequest,
            SdkWireJsonContext.Default.CreatedOAuthClientResponse,
            static body => body,
            cancellationToken);
    }

    public Task<CreateOAuthClientOutcome> CreateOAuthClientAsync(
        string projectId,
        string name,
        IReadOnlyList<string> redirectUris,
        string? scopes = null,
        bool isPublic = true,
        CancellationToken cancellationToken = default) =>
        CreateOAuthClientAsync(projectId, new CreateOAuthClientRequest(name, redirectUris, scopes, isPublic), cancellationToken);

    public Task<ListOAuthClientsOutcome> ListOAuthClientsAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<OAuthClientInfo>, ListOAuthClientsOutcome>(
            ClientsPath(projectId),
            SdkWireJsonContext.Default.ItemsResponseOAuthClientInfo,
            static body => body.Items,
            cancellationToken);

    public Task<DeleteOAuthClientOutcome> DeleteOAuthClientAsync(
        string projectId,
        string clientId,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteOAuthClientOutcome>(
            ClientPath(projectId, clientId),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<OAuthClientInfo>> ListOAuthClientsAsync(
        string projectId,
        PageOptions page,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<OAuthClientInfo>, ListPageOutcome<OAuthClientInfo>>(
            ProjectsClient.WithPage(ClientsPath(projectId), page),
            SdkWireJsonContext.Default.ItemsResponseOAuthClientInfo,
            static body => body.ToPage(),
            cancellationToken);

    public Task<UpdateOAuthClientOutcome> UpdateAsync(
        string projectId,
        string clientId,
        UpdateOAuthClientRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateOAuthClientRequest, OAuthClientInfo, UpdateOAuthClientOutcome>(
            HttpMethod.Patch,
            ClientPath(projectId, clientId),
            request,
            SdkWireJsonContext.Default.UpdateOAuthClientRequest,
            SdkWireJsonContext.Default.OAuthClientInfo,
            static body => body,
            cancellationToken);
    }

    public Task<RotateOAuthClientSecretOutcome> RotateSecretAsync(
        string projectId,
        string clientId,
        CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<CreatedOAuthClientResponse, RotateOAuthClientSecretOutcome>(
            $"{ClientPath(projectId, clientId)}/rotate-secret",
            SdkWireJsonContext.Default.CreatedOAuthClientResponse,
            static body => body,
            cancellationToken);

    public Task<OAuthTokenOutcome> ExchangeCodeAsync(
        string clientId,
        string code,
        string redirectUri,
        string codeVerifier,
        string? clientSecret = null,
        CancellationToken cancellationToken = default) =>
        SendTokenAsync(
            new OAuthTokenRequest(OAuthGrantTypes.AuthorizationCode, clientId, clientSecret, code, redirectUri, codeVerifier),
            cancellationToken);

    public Task<OAuthTokenOutcome> RefreshTokenAsync(
        string clientId,
        string refreshToken,
        string? clientSecret = null,
        string? scope = null,
        CancellationToken cancellationToken = default) =>
        SendTokenAsync(
            new OAuthTokenRequest(OAuthGrantTypes.RefreshToken, clientId, clientSecret, RefreshToken: refreshToken, Scope: scope),
            cancellationToken);

    public Task<GetOidcUserInfoOutcome> GetUserInfoAsync(string? accessToken = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<KeyValuePair<string, string>> headers = accessToken is { Length: > 0 } bearer
            ? [new("Authorization", $"Bearer {bearer}")]
            : [];
        return _transport.SendJsonAsync<OidcUserInfo, GetOidcUserInfoOutcome>(
            HttpMethod.Get,
            "oauth/userinfo",
            null,
            headers,
            SdkWireJsonContext.Default.OidcUserInfo,
            static body => body,
            cancellationToken);
    }

    public Task<RevokeOAuthTokenOutcome> RevokeTokenAsync(
        string clientId,
        string token,
        string? clientSecret = null,
        string? tokenTypeHint = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<OAuthRevokeRequest, OAuthRevokeResponse, RevokeOAuthTokenOutcome>(
            HttpMethod.Post,
            "oauth/revoke",
            new OAuthRevokeRequest(token, clientId, clientSecret, tokenTypeHint),
            SdkWireJsonContext.Default.OAuthRevokeRequest,
            SdkWireJsonContext.Default.OAuthRevokeResponse,
            static body => body,
            cancellationToken);

    private Task<OAuthTokenOutcome> SendTokenAsync(OAuthTokenRequest request, CancellationToken cancellationToken) =>
        _transport.SendBodyAsync<OAuthTokenRequest, OAuthTokenResponse, OAuthTokenOutcome>(
            HttpMethod.Post,
            "oauth/token",
            request,
            SdkWireJsonContext.Default.OAuthTokenRequest,
            SdkWireJsonContext.Default.OAuthTokenResponse,
            static body => body,
            cancellationToken);

    private static string ClientPath(string projectId, string clientId) => $"{ClientsPath(projectId)}/{SdkPath.Segment(clientId)}";

    private static string ClientsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/oauth/clients";
}
