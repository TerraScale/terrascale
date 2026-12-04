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

    public string RevokeApiKeyUrl => ConsoleActions.Url(KeysView.Key, "api-keys/revoke", ProjectId);

    public string CreateOAuthUrl => ConsoleActions.Url(KeysView.Key, "oauth/create", ProjectId);

    public string DeleteOAuthUrl => ConsoleActions.Url(KeysView.Key, "oauth/delete", ProjectId);

    public int ConfidentialCount => OAuthClients.Count(static client => !client.IsPublic);
}

public static class KeysView
{
    public const string Key = "keys";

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

        var (keys, keysError) = KeysOf(await scope.Client.Projects.ListApiKeysAsync(projectId, cancellationToken));
        var (clients, clientsError) = ClientsOf(await scope.Client.OAuthClients.ListOAuthClientsAsync(projectId, cancellationToken));
        var model = new KeysTabModel(projectId, keys, keysError, clients, clientsError, ConsoleActions.LiveLabel(trigger, now));
        await DashboardResponses.PatchTabAsync<KeysTab>(writer, DashboardResponses.Parameters((nameof(KeysTab.Model), model)), cancellationToken);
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
