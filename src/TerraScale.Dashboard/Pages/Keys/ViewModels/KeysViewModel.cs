using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys.ViewModels;

public sealed class KeysViewModel(DashboardOptions options, TimeProvider timeProvider)
{
    public async ValueTask<KeysTabModel> LoadAsync(
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var projectId = scope.RequireProjectId;
        if (string.Equals(projectId, options.PlatformProjectId, StringComparison.Ordinal))
        {
            return new KeysTabModel(projectId, [], null, [], null, ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
        }

        var limits = KeyCapabilitiesAsync(scope.Client, cancellationToken);
        var ended = EndedKeys.OfProjectAsync(scope.Client, projectId, timeProvider.GetUtcNow(), cancellationToken);
        var (keys, keysError) = KeysOf(await PagedListing.ApiKeysAsync(scope.Client, projectId, cancellationToken));
        var capabilities = await limits;
        return new KeysTabModel(projectId, keys, keysError, [], null, ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()))
        {
            UnverifiedEmail = scope.User.Info.EmailVerified ? null : scope.User.Email,
            Ended = await ended,
            TenantLimits = capabilities?.TenantLimits == true,
            AppScopes = capabilities?.AppScopes == true,
            Functions = scope.User.Products.Functions,
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> UpdateKeyTenantsAsync(
        TerraScaleClient sdk,
        string projectId,
        UpdateKeyTenantsInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.KeyId.Length == 0)
        {
            return new ConsoleInvalid("Key required", "Choose the API key whose tenant access should change.");
        }

        if (TenantsOf(input.Tenants) is not { } tenants)
        {
            return new ConsoleInvalid("Tenant access required", "Choose no tenants, all tenants, or the tenants this key may reach.");
        }

        if (tenants is { Mode: ApiKeyTenants.Selected, Ids: null, Types: null, ExternalIdPrefixes: null })
        {
            return new ConsoleInvalid("Tenants required", KeysRoutes.TenantChoiceRequiredMessage);
        }

        var request = new UpdateApiKeyRequest { Tenants = tenants, ProjectDatabases = input.Tenants.ProjectDatabases };
        return await sdk.Projects.UpdateApiKeyAsync(projectId, input.KeyId, request, cancellationToken) switch
        {
            ApiKeyInfo updated => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"'{updated.Name}' now reaches {KeysRoutes.DescribeTenants(updated).ToLowerInvariant()}. Open sessions pick this up on their next request.",
                "Tenant access updated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static async Task<KeyAccessCapability?> KeyCapabilitiesAsync(TerraScaleClient sdk, CancellationToken cancellationToken) =>
        await sdk.Discovery.GetDiscoveryAsync(cancellationToken) switch
        {
            DiscoveryResponse discovery => discovery.Capabilities?.Keys,
            ApiFailure => null,
        };

    private static ApiKeyTenants? TenantsOf(KeyTenantInput input) => input.Mode switch
    {
        ApiKeyTenants.All => ApiKeyTenants.AllTenants,
        ApiKeyTenants.None => ApiKeyTenants.NoTenants,
        ApiKeyTenants.Selected => ApiKeyTenants.Choose(
            KeysRoutes.SplitList(input.Ids),
            KeysRoutes.SplitList(input.Types),
            KeysRoutes.SplitLines(input.Prefixes)),
        _ => null,
    };

    public async ValueTask<ConsoleCommandOutcome> CreateApiKeyAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateApiKeyInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name.Trim();
        if (name.Length is 0 or > KeysRoutes.MaxApiKeyNameLength || name.Any(char.IsControl))
        {
            return new ConsoleInvalid("Invalid key name", $"Use 1 to {KeysRoutes.MaxApiKeyNameLength} printable characters for the API key name.");
        }

        var scopesRequested = input.Scopes
            .Select(static value => value.Trim())
            .Where(static value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (scopesRequested.Length == 0)
        {
            return new ConsoleInvalid("Scope required", KeysRoutes.ScopeRequiredMessage);
        }

        if (scopesRequested.FirstOrDefault(static value => !KeysRoutes.IsKnownApiKeyScope(value)) is { } unknown)
        {
            return new ConsoleInvalid("Unknown scope", $"'{unknown}' is not a supported API key scope.");
        }

        if (!KeysRoutes.TryExpiry(input.ExpiresInDays, timeProvider.GetUtcNow(), out var expiresAt))
        {
            return new ConsoleInvalid("Expiry not supported", "Choose one of the listed expiry options.");
        }

        var tenants = TenantsOf(input.Tenants);
        if (tenants is { Mode: ApiKeyTenants.Selected, Ids: null, Types: null, ExternalIdPrefixes: null })
        {
            return new ConsoleInvalid("Tenants required", KeysRoutes.TenantChoiceRequiredMessage);
        }

        var request = new CreateApiKeyRequest(name)
        {
            Scopes = scopesRequested,
            ExpiresAt = expiresAt,
            Tenants = tenants,
            ProjectDatabases = input.Tenants.ProjectDatabases,
        };
        return await sdk.Projects.CreateApiKeyAsync(projectId, request, cancellationToken) switch
        {
            CreatedApiKeyResponse created => new ConsoleRevealed(
                ApiKeyReveal($"API key '{created.Key.Name}' created", created, input.EmailVerified),
                null,
                DashboardTones.Ok,
                $"API key '{created.Key.Name}' is ready.",
                "Key created"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> RotateApiKeyAsync(
        TerraScaleClient sdk,
        string projectId,
        string keyId,
        bool emailVerified,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(keyId);
        if (keyId.Length == 0)
        {
            return new ConsoleInvalid("Key required", "Choose the API key to rotate.");
        }

        return await sdk.Projects.RotateApiKeyAsync(projectId, keyId, cancellationToken) switch
        {
            CreatedApiKeyResponse rotated => new ConsoleRevealed(
                ApiKeyReveal($"API key '{rotated.Key.Name}' rotated", rotated, emailVerified),
                null,
                DashboardTones.Ok,
                $"The old secret for '{rotated.Key.Name}' no longer works.",
                "Key rotated"),
            ApiFailure expired when expired.Code == "key_expired" => new ConsoleInvalid("API key expired", expired.Message),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> RevokeApiKeyAsync(
        TerraScaleClient sdk,
        string projectId,
        string keyId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(keyId);
        if (keyId.Length == 0)
        {
            return new ConsoleInvalid("Key required", "Choose the API key to revoke.");
        }

        return await sdk.Projects.RevokeApiKeyAsync(projectId, keyId, cancellationToken) switch
        {
            DeletedResponse => new ConsoleApplied(null, DashboardTones.Ok, "The API key was revoked.", "Key revoked"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> CreateOAuthClientAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateOAuthClientInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var redirectUris = KeysRoutes.ParseRedirectUris(input.RedirectUrisRaw);
        if (input.Name.Trim().Length is 0 or > KeysRoutes.MaxNameLength)
        {
            return new ConsoleInvalid("Name required", $"Give the application a name of 1 to {KeysRoutes.MaxNameLength} characters.");
        }

        if (redirectUris.Count == 0)
        {
            return new ConsoleInvalid("Redirect URI required", "Add at least one redirect URI.");
        }

        if (input.Scopes.Count == 0)
        {
            return new ConsoleInvalid("Scope required", "Select at least one permission for the application.");
        }

        var isPublic = !string.Equals(input.ClientType, "confidential", StringComparison.Ordinal);
        return await sdk.OAuthClients.CreateOAuthClientAsync(
            projectId,
            input.Name.Trim(),
            redirectUris,
            string.Join(' ', input.Scopes),
            isPublic,
            cancellationToken) switch
        {
            CreatedOAuthClientResponse created => CreatedOAuthClient(created),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> UpdateOAuthClientAsync(
        TerraScaleClient sdk,
        string projectId,
        UpdateOAuthClientInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var redirectUris = KeysRoutes.ParseRedirectUris(input.RedirectUrisRaw);
        if (input.ClientId.Length == 0)
        {
            return new ConsoleInvalid("Client required", "Choose the OAuth application to edit.");
        }

        if (input.Name.Trim().Length is 0 or > KeysRoutes.MaxNameLength)
        {
            return new ConsoleInvalid("Name required", $"Give the application a name of 1 to {KeysRoutes.MaxNameLength} characters.");
        }

        if (redirectUris.Count == 0)
        {
            return new ConsoleInvalid("Redirect URI required", "Add at least one redirect URI.");
        }

        var request = new UpdateOAuthClientRequest(input.Name.Trim(), redirectUris);
        return await sdk.OAuthClients.UpdateAsync(projectId, input.ClientId, request, cancellationToken) switch
        {
            OAuthClientInfo updated => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"'{updated.Name}' now allows {updated.RedirectUris.Count} redirect URIs.",
                "Application updated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> RotateOAuthSecretAsync(
        TerraScaleClient sdk,
        string projectId,
        string clientId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(clientId);
        if (clientId.Length == 0)
        {
            return new ConsoleInvalid("Client required", "Choose the OAuth application whose secret should rotate.");
        }

        return await sdk.OAuthClients.RotateSecretAsync(projectId, clientId, cancellationToken) switch
        {
            CreatedOAuthClientResponse { ClientSecret: { Length: > 0 } secret } rotated => new ConsoleRevealed(
                OAuthReveal($"Client secret for '{rotated.Client.Name}' rotated", rotated.Client, secret),
                null,
                DashboardTones.Ok,
                $"The previous secret for '{rotated.Client.Name}' no longer works.",
                "Secret rotated"),
            CreatedOAuthClientResponse rotated => new ConsoleInvalid(
                "No secret",
                $"'{rotated.Client.Name}' is a public app and has no secret to rotate."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> DeleteOAuthClientAsync(
        TerraScaleClient sdk,
        string projectId,
        string clientId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(clientId);
        if (clientId.Length == 0)
        {
            return new ConsoleInvalid("Client required", "Choose the OAuth application to delete.");
        }

        return await sdk.OAuthClients.DeleteOAuthClientAsync(projectId, clientId, cancellationToken) switch
        {
            DeletedResponse => new ConsoleApplied(null, DashboardTones.Ok, "The OAuth app was deleted and the tokens it issued stopped working.", "OAuth app deleted"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static ConsoleCommandOutcome CreatedOAuthClient(CreatedOAuthClientResponse created)
    {
        if (created.ClientSecret is not { Length: > 0 } secret)
        {
            return new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"'{created.Client.Name}' is registered. It has no secret, so sign people in with PKCE.",
                "OAuth app registered");
        }

        return new ConsoleRevealed(
            OAuthReveal($"OAuth app '{created.Client.Name}' registered", created.Client, secret),
            null,
            DashboardTones.Ok,
            $"'{created.Client.Name}' is registered.",
            "OAuth app registered");
    }

    private static SecretReveal ApiKeyReveal(string title, CreatedApiKeyResponse created, bool emailVerified)
    {
        var expiry = created.Key.ExpiresAt is { } expires ? DashboardFormat.Date(expires) : "Never";
        return new SecretReveal(
            title,
            (emailVerified ? string.Empty : "This key stops working when you verify your email address. ")
            + $"Scopes: {KeysRoutes.ScopesText(created.Key)} · Tenants: {KeysRoutes.DescribeTenants(created.Key)} · Expires: {expiry}. Use this key as a Bearer token from your servers and keep it out of browsers and source control.",
            "API key",
            created.Secret,
            []);
    }

    private static SecretReveal OAuthReveal(string title, OAuthClientInfo client, string secret) =>
        new(
            title,
            $"Configured with {client.RedirectUris.Count} redirect {(client.RedirectUris.Count == 1 ? "URI" : "URIs")}. Store the client secret on your server and send it to /oauth/token with the client ID.",
            "Client secret",
            secret,
            [new SecretDetail("Client ID", client.ClientId)]);

    private static (IReadOnlyList<ApiKeyInfo> Items, DashboardError? Error) KeysOf(PagedListingOutcome<ApiKeyInfo> outcome) => outcome switch
    {
        IReadOnlyList<ApiKeyInfo> items => ([.. items.OrderByDescending(static key => key.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
