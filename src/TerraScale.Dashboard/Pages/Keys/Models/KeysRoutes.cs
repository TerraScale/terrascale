using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys.Models;

public static class KeysRoutes
{
    public const string Key = "keys";
    public const string ApiKeyFormId = "keys-api-form";
    public const string OAuthFormId = "keys-oauth-form";
    public const int MaxApiKeyNameLength = 80;
    public const int MaxNameLength = 100;

    public const string ScopeRequiredMessage = "Choose at least one scope. Pick read, write and admin together for full access.";

    public static readonly IReadOnlyList<string> ApiKeyScopeOptions = [ApiKeyScopes.Read, ApiKeyScopes.Write, ApiKeyScopes.Admin];

    public static readonly IReadOnlyList<(string Scope, string Description)> ApiKeyScopeDescriptions =
    [
        (ApiKeyScopes.Read, "View documents, files and analytics."),
        (ApiKeyScopes.Write, "Create, update and delete documents and files."),
        (ApiKeyScopes.Admin, "Manage databases, collections, indexes, buckets, webhooks and backups. View the audit log."),
    ];

    public static string SubmitWithScope(string url) =>
        "const boxes = [...el.querySelectorAll('input[name=scopes]')]; const chosen = boxes.some(box => box.checked); "
        + $"boxes[0].setCustomValidity(chosen ? '' : {DashboardJson.JsString(ScopeRequiredMessage)}); "
        + $"chosen ? {ConsoleActions.Submit(url)} : boxes[0].reportValidity()";

    public const string ScopeReset = "el.querySelectorAll('input[name=scopes]').forEach(box => box.setCustomValidity(''))";

    public static readonly IReadOnlyList<string> OAuthScopeOptions = ["openid", "profile", "email", "offline_access"];

    public static readonly IReadOnlyList<(string Value, string Label)> ExpiryOptions =
    [
        (string.Empty, "Never expires"),
        ("7", "7 days"),
        ("30", "30 days"),
        ("90", "90 days"),
        ("365", "1 year"),
    ];

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "project_members", "api_keys", "oauth_clients", "projects" };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string ActionUrl(string action, string projectId) =>
        ConsoleActions.Url(Key, action, projectId, ("section", action.StartsWith("oauth/", StringComparison.Ordinal) ? "oauth" : null));

    public static bool TryExpiry(string raw, DateTimeOffset now, out DateTimeOffset? expiresAt)
    {
        ArgumentNullException.ThrowIfNull(raw);
        expiresAt = null;
        if (raw.Length == 0)
        {
            return true;
        }

        if (!ExpiryOptions.Any(option => string.Equals(option.Value, raw, StringComparison.Ordinal))
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
        {
            return false;
        }

        expiresAt = now.AddDays(days);
        return true;
    }

    public static string ScopesText(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Scopes is { Count: > 0 } scopes ? string.Join(", ", scopes) : "Full access";
    }

    public static IReadOnlyList<string> ParseRedirectUris(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return [.. raw.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];
    }
}
