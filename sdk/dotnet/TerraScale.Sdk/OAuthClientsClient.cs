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
            static body => body.Items,
            cancellationToken);

    public Task<DeleteOAuthClientOutcome> DeleteOAuthClientAsync(
        string projectId,
        string clientId,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteOAuthClientOutcome>(
            $"{ClientsPath(projectId)}/{SdkPath.Segment(clientId)}",
            static body => body,
            cancellationToken);

    private static string ClientsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/oauth/clients";
}
