using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys.Models;

public static partial class KeysRoutes
{
    public const string ReachRoute = "/app/_/keys/reach";

    public const string ReachKeyQuery = "keyId";

    public const string ReachUnavailableMessage = "The tenants this key reached could not be loaded. Close and open this panel to try again.";

    public const int ReachListLimit = 500;

    public const string ReachIncompleteMessage = "This list may be incomplete: under heavy load since this server last started, some tenant reaches were not recorded.";

    public static string ReachElementId(string keyId) => $"keys-reach-{keyId}";

    public static string LoadReach(string projectId, string keyId) =>
        $"@get({DashboardJson.JsString(WorkspaceExpressions.WithQuery(ReachRoute, (DashboardTabScopes.ProjectQuery, projectId), (ReachKeyQuery, keyId)))}, {{requestCancellation: 'disabled', retryMaxCount: 2}})";

    public const string TenantLimitsPendingMessage = "Limiting a key to chosen tenants or to tenant databases becomes available once every TerraScale server runs the release that enforces it. Until then, new keys follow their scopes.";

    public const string TenantChoiceRequiredMessage = "Add at least one tenant id, tenant type, or external id prefix.";

    public static string TenantsSlideOverId(string keyId) => $"keys-tenants-{keyId}";

    public static string TenantMode(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Tenants?.Mode ?? ApiKeyTenants.None;
    }

    public static string DescribeTenants(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Tenants switch
        {
            null => "No tenants",
            { Mode: ApiKeyTenants.All } => "All tenants",
            { Mode: ApiKeyTenants.Selected } chosen => DescribeChosen(chosen),
            { } => "No tenants",
        };
    }

    public static string TenantsTone(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return TenantMode(key) switch
        {
            ApiKeyTenants.All => "amber",
            ApiKeyTenants.Selected => "cobalt",
            _ => "teal",
        };
    }

    public static string JoinList(IReadOnlyList<string>? values) =>
        values is { Count: > 0 } ? string.Join('\n', values) : string.Empty;

    public static IReadOnlyList<string>? SplitLines(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var values = raw
            .Split('\n')
            .Select(static line => line.TrimEnd('\r'))
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return values.Length == 0 ? null : values;
    }

    public static IReadOnlyList<string>? SplitList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var values = raw
            .Split([',', '\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return values.Length == 0 ? null : values;
    }

    private static string DescribeChosen(ApiKeyTenants chosen)
    {
        var parts = new List<string>(3);
        if (chosen.Ids is { Count: > 0 } ids)
        {
            parts.Add(ids.Count == 1 ? "1 tenant" : $"{ids.Count} tenants");
        }

        if (chosen.Types is { Count: > 0 } types)
        {
            parts.Add($"type {string.Join(", ", types)}");
        }

        if (chosen.ExternalIdPrefixes is { Count: > 0 } prefixes)
        {
            parts.Add($"ids starting {string.Join(", ", prefixes.Select(static prefix => $"\"{prefix}\""))}");
        }

        return parts.Count == 0 ? "Chosen tenants" : $"Chosen: {string.Join(" · ", parts)}";
    }
}
