using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys.ViewModels;

public sealed class KeysViewModel(TimeProvider timeProvider)
{
    public async ValueTask<KeysTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var keysTask = PagedListing.ApiKeysAsync(sdk, projectId, cancellationToken);
        var clientsTask = PagedListing.OAuthClientsAsync(sdk, projectId, cancellationToken);
        await Task.WhenAll(keysTask, clientsTask);
        var (keys, keysError) = KeysOf(await keysTask);
        var (clients, clientsError) = ClientsOf(await clientsTask);
        return new KeysTabModel(projectId, keys, keysError, clients, clientsError, ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
    }

    public async ValueTask<ConsoleCommandOutcome> CreateApiKeyAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateApiKeyInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Name.Length is 0 or > KeysRoutes.MaxApiKeyNameLength || input.Name.Any(char.IsControl))
        {
            return new ConsoleInvalid("Invalid key name", $"Use 1 to {KeysRoutes.MaxApiKeyNameLength} printable characters for the API key name.");
        }

        if (input.Scopes.FirstOrDefault(static value => !KeysRoutes.ApiKeyScopeOptions.Contains(value, StringComparer.Ordinal)) is { } unknown)
        {
            return new ConsoleInvalid("Unknown scope", $"'{unknown}' is not an API key scope. Choose from read, write and admin.");
        }

        var scopesRequested = input.Scopes.ToArray();
        if (scopesRequested.Length == 0)
        {
            return new ConsoleInvalid("Scope required", KeysRoutes.ScopeRequiredMessage);
        }

        if (!KeysRoutes.TryExpiry(input.ExpiresInDays, timeProvider.GetUtcNow(), out var expiresAt))
        {
            return new ConsoleInvalid("Expiry not supported", "Choose one of the listed expiry options.");
        }

        return await sdk.Projects.CreateApiKeyAsync(
            projectId,
            input.Name,
            scopesRequested,
            expiresAt,
            cancellationToken) switch
        {
            CreatedApiKeyResponse created => new ConsoleRevealed(
                ApiKeyReveal($"API key '{created.Key.Name}' created", created),
                KeysRoutes.ApiKeyFormId,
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
                ApiKeyReveal($"API key '{rotated.Key.Name}' rotated", rotated),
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
        if (input.Name.Length is 0 or > KeysRoutes.MaxNameLength)
        {
            return new ConsoleInvalid("Name required", $"Give the application a name of 1 to {KeysRoutes.MaxNameLength} characters.");
        }

        if (redirectUris.Count == 0)
        {
            return new ConsoleInvalid("Redirect URI required", "Add at least one redirect URI.");
        }

        var isPublic = !string.Equals(input.ClientType, "confidential", StringComparison.Ordinal);
        return await sdk.OAuthClients.CreateOAuthClientAsync(
            projectId,
            input.Name,
            redirectUris,
            input.Scopes.Count > 0 ? string.Join(' ', input.Scopes) : null,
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

        if (input.Name.Length is 0 or > KeysRoutes.MaxNameLength)
        {
            return new ConsoleInvalid("Name required", $"Give the application a name of 1 to {KeysRoutes.MaxNameLength} characters.");
        }

        if (redirectUris.Count == 0)
        {
            return new ConsoleInvalid("Redirect URI required", "Add at least one redirect URI.");
        }

        var request = new UpdateOAuthClientRequest(input.Name, redirectUris);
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
                $"The previous secret for {rotated.Client.ClientId} no longer works.",
                "Secret rotated"),
            CreatedOAuthClientResponse rotated => new ConsoleInvalid(
                "No secret",
                $"{rotated.Client.ClientId} is a public client and has no secret to rotate."),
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
            DeletedResponse => new ConsoleApplied(null, DashboardTones.Ok, $"OAuth application {clientId} was deleted.", "Application deleted"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static ConsoleCommandOutcome CreatedOAuthClient(CreatedOAuthClientResponse created)
    {
        if (created.ClientSecret is not { Length: > 0 } secret)
        {
            return new ConsoleApplied(
                KeysRoutes.OAuthFormId,
                DashboardTones.Ok,
                $"Public client {created.Client.ClientId} is ready. Use PKCE with /oauth/authorize.",
                "OAuth application created");
        }

        return new ConsoleRevealed(
            OAuthReveal($"OAuth application '{created.Client.Name}' created", created.Client, secret),
            KeysRoutes.OAuthFormId,
            DashboardTones.Ok,
            $"Confidential client {created.Client.ClientId} is ready.",
            "OAuth application created");
    }

    private static SecretReveal ApiKeyReveal(string title, CreatedApiKeyResponse created) =>
        new(
            title,
            "Use this key as a Bearer token from your servers. Keep it out of browsers and source control.",
            "API key",
            created.Secret,
            [
                new SecretDetail("Key ID", created.Key.Id),
                new SecretDetail("Prefix", created.Key.Prefix),
                new SecretDetail("Scopes", KeysRoutes.ScopesText(created.Key)),
                new SecretDetail("Expires", created.Key.ExpiresAt is { } expires ? DashboardFormat.Date(expires) : "Never"),
            ])
        {
            QuickConnectProjectId = created.Key.ProjectId,
        };

    private static SecretReveal OAuthReveal(string title, OAuthClientInfo client, string secret) =>
        new(
            title,
            "Store the client secret on your server and send it to /oauth/token with the client ID.",
            "Client secret",
            secret,
            [new SecretDetail("Client ID", client.ClientId), new SecretDetail("Redirect URIs", string.Join(", ", client.RedirectUris))]);

    private static (IReadOnlyList<ApiKeyInfo> Items, DashboardError? Error) KeysOf(PagedListingOutcome<ApiKeyInfo> outcome) => outcome switch
    {
        IReadOnlyList<ApiKeyInfo> items => ([.. items.OrderByDescending(static key => key.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<OAuthClientInfo> Items, DashboardError? Error) ClientsOf(PagedListingOutcome<OAuthClientInfo> outcome) => outcome switch
    {
        IReadOnlyList<OAuthClientInfo> items => ([.. items.OrderByDescending(static client => client.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
