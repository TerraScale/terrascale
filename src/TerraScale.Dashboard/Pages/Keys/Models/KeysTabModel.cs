using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys.Models;

public sealed record KeysTabModel(
    string ProjectId,
    IReadOnlyList<ApiKeyInfo> ApiKeys,
    DashboardError? ApiKeysError,
    IReadOnlyList<OAuthClientInfo> OAuthClients,
    DashboardError? OAuthError,
    string LiveLabel)
{
    public string? UnverifiedEmail { get; init; }

    public IReadOnlyList<EndedKey> Ended { get; init; } = [];

    public string EndedAuditUrl => $"{DashboardTabs.PageUrl(DashboardTabs.Audit, ProjectId)}&action={EndedKeys.RevokedAction}";

    public bool TenantLimits { get; init; }

    public bool Functions { get; init; }

    public bool AppScopes { get; init; }

    public IReadOnlyList<ScopeDomainGroup> ScopeDomains => (AppScopes, Functions) switch
    {
        (true, true) => KeysRoutes.ScopeDomainsWithFunctions,
        (true, false) => KeysRoutes.ScopeDomains,
        (false, true) => KeysRoutes.LegacyDomainsWithFunctions,
        (false, false) => KeysRoutes.LegacyDomains,
    };

    public int ScopeCount => ScopeDomains.Sum(static domain => domain.Scopes.Count);

    public string ScopesOf(ScopePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (!string.Equals(preset.Scopes, KeysRoutes.FullAccessPresetScopes, StringComparison.Ordinal))
        {
            return preset.Scopes;
        }

        var scopes = AppScopes ? preset.Scopes : KeysRoutes.LegacyAdminScopes;
        return Functions
            ? string.Join(' ', [scopes, .. KeysRoutes.FunctionsDomain.Scopes.Select(static scope => scope.Value)])
            : scopes;
    }

    public string UpdateKeyTenantsUrl => KeysRoutes.ActionUrl("api-keys/tenants", ProjectId);

    public bool NeedsAdminRole => ApiKeysError is { NeedsAdminRole: true };

    public string CreateApiKeyUrl => KeysRoutes.ActionUrl("api-keys/create", ProjectId);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([KeysRoutes.Key, ProjectId, action, .. keys]);

    public string RevokeApiKeyUrl => KeysRoutes.ActionUrl("api-keys/revoke", ProjectId);

    public string RotateApiKeyUrl => KeysRoutes.ActionUrl("api-keys/rotate", ProjectId);

    public int UsedApiKeysCount => ApiKeys.Count(static key => key.LastUsedAt is not null);

    public int ActiveApiKeysCount(DateTimeOffset now) =>
        ApiKeys.Count(key => key.ExpiresAt is null || key.ExpiresAt > now);

    public int ExpiredApiKeysCount(DateTimeOffset now) =>
        ApiKeys.Count(key => key.ExpiresAt is { } expires && expires <= now);

    public int ExpiringSoonApiKeysCount(DateTimeOffset now) =>
        ApiKeys.Count(key => key.ExpiresAt is { } expires && expires > now && expires <= now.AddDays(14));

    public DateTimeOffset? LastUsedApiKeyAt
    {
        get
        {
            DateTimeOffset? latest = null;
            foreach (var key in ApiKeys)
            {
                if (key.LastUsedAt is { } used && (latest is null || used > latest.Value))
                {
                    latest = used;
                }
            }

            return latest;
        }
    }
}
