using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys;

public sealed record KeysTabModel(
    string ProjectId,
    IReadOnlyList<ApiKeyInfo> ApiKeys,
    DashboardError? ApiKeysError,
    IReadOnlyList<OAuthClientInfo> OAuthClients,
    DashboardError? OAuthError,
    string LiveLabel)
{
    public string CreateApiKeyUrl => ConsoleActions.Url(KeysView.Key, "api-keys/create", ProjectId);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([KeysView.Key, ProjectId, action, .. keys]);

    public string RevokeApiKeyUrl => ConsoleActions.Url(KeysView.Key, "api-keys/revoke", ProjectId);

    public string RotateApiKeyUrl => ConsoleActions.Url(KeysView.Key, "api-keys/rotate", ProjectId);

    public string UpdateOAuthUrl => ConsoleActions.Url(KeysView.Key, "oauth/update", ProjectId);

    public string RotateOAuthUrl => ConsoleActions.Url(KeysView.Key, "oauth/rotate-secret", ProjectId);

    public string CreateOAuthUrl => ConsoleActions.Url(KeysView.Key, "oauth/create", ProjectId);

    public string DeleteOAuthUrl => ConsoleActions.Url(KeysView.Key, "oauth/delete", ProjectId);

    public int ConfidentialCount => OAuthClients.Count(static client => !client.IsPublic);
}

public static class KeysView
{
    public const string Key = "keys";
    public const string ApiKeyFormId = "keys-api-form";
    public const string OAuthFormId = "keys-oauth-form";
    public const int MaxNameLength = 100;

    public static readonly IReadOnlyList<string> ApiKeyScopeOptions = [ApiKeyScopes.Read, ApiKeyScopes.Write, ApiKeyScopes.Admin];

    public static readonly IReadOnlyList<(string Value, string Label)> ExpiryOptions =
    [
        (string.Empty, "Never expires"),
        ("7", "7 days"),
        ("30", "30 days"),
        ("90", "90 days"),
        ("365", "1 year"),
    ];

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "api_keys", "oauth_clients", "projects" };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static DatastarResponse Fragment(DashboardTabScope scope, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, null, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var keysTask = scope.Client.Projects.ListApiKeysAsync(projectId, cancellationToken);
        var clientsTask = scope.Client.OAuthClients.ListOAuthClientsAsync(projectId, cancellationToken);
        await Task.WhenAll(keysTask, clientsTask);
        var (keys, keysError) = KeysOf(await keysTask);
        var (clients, clientsError) = ClientsOf(await clientsTask);
        var model = new KeysTabModel(projectId, keys, keysError, clients, clientsError, ConsoleActions.LiveLabel(trigger, now));
        await DashboardResponses.PatchTabAsync<KeysTab>(writer, DashboardResponses.Parameters((nameof(KeysTab.Model), model)), cancellationToken);
    }

    public static bool TryExpiry(string raw, DateTimeOffset now, out DateTimeOffset? expiresAt)
    {
        expiresAt = null;
        if (raw.Length == 0)
        {
            return true;
        }

        if (!ExpiryOptions.Any(option => string.Equals(option.Value, raw, StringComparison.Ordinal))
            || !int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var days))
        {
            return false;
        }

        expiresAt = now.AddDays(days);
        return true;
    }

    public static SecretReveal ApiKeyReveal(string title, CreatedApiKeyResponse created)
    {
        ArgumentNullException.ThrowIfNull(created);
        return new SecretReveal(
            title,
            "Use this key as a Bearer token from your servers. Keep it out of browsers and source control.",
            "API key",
            created.Secret,
            [
                new SecretDetail("Key ID", created.Key.Id),
                new SecretDetail("Prefix", created.Key.Prefix),
                new SecretDetail("Scopes", ScopesText(created.Key)),
                new SecretDetail("Expires", created.Key.ExpiresAt is { } expires ? DashboardFormat.Date(expires) : "Never"),
            ])
        {
            QuickConnectProjectId = created.Key.ProjectId,
        };
    }

    public static SecretReveal OAuthReveal(string title, OAuthClientInfo client, string secret)
    {
        ArgumentNullException.ThrowIfNull(client);
        return new SecretReveal(
            title,
            "Store the client secret on your server and send it to /oauth/token with the client ID.",
            "Client secret",
            secret,
            [new SecretDetail("Client ID", client.ClientId), new SecretDetail("Redirect URIs", string.Join(", ", client.RedirectUris))]);
    }

    public static string ScopesText(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Scopes is { Count: > 0 } scopes ? string.Join(", ", scopes) : "Full access";
    }

    public static IReadOnlyList<string> ParseRedirectUris(string raw) =>
        [.. raw.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];

    private static (IReadOnlyList<ApiKeyInfo> Items, DashboardError? Error) KeysOf(ListApiKeysOutcome outcome) => outcome switch
    {
        IReadOnlyList<ApiKeyInfo> items => ([.. items.OrderByDescending(static key => key.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<OAuthClientInfo> Items, DashboardError? Error) ClientsOf(ListOAuthClientsOutcome outcome) => outcome switch
    {
        IReadOnlyList<OAuthClientInfo> items => ([.. items.OrderByDescending(static client => client.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
