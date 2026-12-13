using System.Globalization;
using TerraScale.Dashboard.Runtime;
using TerraScale.Ui.Components;

namespace TerraScale.Dashboard.Pages.Keys.Models;

public static class KeysRoutes
{
    public const string Key = "keys";
    public const string ApiKeyFormId = "keys-api-form";
    public const string OAuthFormId = "keys-oauth-form";
    public const int MaxApiKeyNameLength = 80;
    public const int MaxNameLength = 100;

    public const string ScopeRequiredMessage = "Choose at least one permission before creating the key.";

    public static readonly IReadOnlyList<string> ApiKeyScopeOptions = [ApiKeyScopes.Read, ApiKeyScopes.Write, ApiKeyScopes.Admin];

    public static readonly IReadOnlyList<string> DefaultApiKeyScopes = [ApiKeyScopes.Read, ApiKeyScopes.Write];

    public static readonly IReadOnlyList<ScopePillOption> ApiKeyScopePillOptions =
    [
        new(ApiKeyScopes.Read, "read", "Query data & files"),
        new(ApiKeyScopes.Write, "write", "Insert, update & delete"),
        new(ApiKeyScopes.Admin, "admin", "Schema, buckets & webhooks", Danger: true),
    ];

    public static readonly IReadOnlyList<string> OAuthScopeOptions = ["openid", "profile", "email", "offline_access"];

    public static readonly IReadOnlyList<ScopePillOption> OAuthScopePillOptions =
    [
        new("openid", "openid", "Confirm identity"),
        new("profile", "profile", "Read name and profile"),
        new("email", "email", "Read email and verification status"),
        new("offline_access", "offline_access", "Stay signed in between visits"),
    ];

    public static readonly IReadOnlyList<ScopePillOption> OAuthClientTypeOptions =
    [
        new("public", "Public", "SPA or mobile (PKCE)"),
        new("confidential", "Confidential", "Server with secret"),
    ];

    public static readonly IReadOnlyList<string> DefaultOAuthClientType = ["public"];

    public static string SubmitWithScope(string url) =>
        "const boxes = [...el.querySelectorAll('input[name=scopes]')]; "
        + "const chosen = boxes.some(box => box.checked); "
        + "const err = el.querySelector('[data-scope-error]'); "
        + $"err && (err.textContent = chosen ? '' : {DashboardJson.JsString(ScopeRequiredMessage)}, err.hidden = chosen); "
        + $"chosen ? {ConsoleActions.Submit(url)} : boxes[0]?.focus()";

    public const string CloseSlideOversScript =
        "document.querySelectorAll('[data-tab=\"keys\"] dialog.ts-slideover').forEach(d => { "
        + "if (d.open && typeof d.close === 'function') { d.close(); } "
        + "const f = d.querySelector('form'); if (f) { f.reset(); } "
        + "const err = d.querySelector('[data-scope-error]'); if (err) { err.textContent = ''; err.hidden = true; } "
        + "const picker = d.querySelector('[data-scope-picker]'); if (picker) { picker.dispatchEvent(new Event('change')); } "
        + "});";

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
        ConsoleActions.Url(Key, action, projectId);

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
