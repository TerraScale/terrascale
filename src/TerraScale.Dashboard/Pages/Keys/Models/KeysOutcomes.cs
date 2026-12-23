namespace TerraScale.Dashboard.Pages.Keys.Models;

public sealed record CreateApiKeyInput(string Name, IReadOnlyList<string> Scopes, string ExpiresInDays, bool EmailVerified)
{
    public KeyTenantInput Tenants { get; init; } = KeyTenantInput.MatchScopes;
}

public sealed record KeyTenantInput(string Mode, string Ids, string Types, string Prefixes, bool ProjectDatabases)
{
    public const string Auto = "auto";

    public static KeyTenantInput MatchScopes { get; } = new(Auto, string.Empty, string.Empty, string.Empty, true);
}

public sealed record UpdateKeyTenantsInput(string KeyId, KeyTenantInput Tenants);

public sealed record CreateOAuthClientInput(string Name, string RedirectUrisRaw, IReadOnlyList<string> Scopes, string ClientType);

public sealed record UpdateOAuthClientInput(string ClientId, string Name, string RedirectUrisRaw);
