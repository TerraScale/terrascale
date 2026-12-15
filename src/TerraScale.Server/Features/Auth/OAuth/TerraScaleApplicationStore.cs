using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed class TerraScaleApplicationStore(AuthStore authStore) : IOpenIddictApplicationStore<OAuthApplication>
{
    private const string ManagedElsewhere = "TerraScale OAuth clients are managed through the project OAuth client API.";

    private static readonly ImmutableArray<string> PkceRequirement = [Requirements.Features.ProofKeyForCodeExchange];

    public async ValueTask<OAuthApplication?> FindByIdAsync(string identifier, CancellationToken cancellationToken) =>
        OAuthStoreResults.Application(await authStore.GetOAuthClientByIdAsync(identifier, cancellationToken));

    public async ValueTask<OAuthApplication?> FindByClientIdAsync(string identifier, CancellationToken cancellationToken) =>
        OAuthStoreResults.Application(await authStore.GetOAuthClientByClientIdAsync(identifier, cancellationToken));

    public ValueTask<string?> GetIdAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(application.Id);

    public ValueTask<string?> GetClientIdAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(application.ClientId);

    public ValueTask<string?> GetClientSecretAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(application.Client.SecretHash is { Length: > 0 } hash ? hash : null);

    public ValueTask<string?> GetClientTypeAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(application.Client.Info.IsPublic ? ClientTypes.Public : ClientTypes.Confidential);

    public ValueTask<string?> GetApplicationTypeAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(ApplicationTypes.Web);

    public ValueTask<string?> GetConsentTypeAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(ConsentTypes.Explicit);

    public ValueTask<string?> GetDisplayNameAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(application.Client.Info.Name);

    public ValueTask<ImmutableDictionary<CultureInfo, string>> GetDisplayNamesAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableDictionary<CultureInfo, string>.Empty);

    public ValueTask<JsonWebKeySet?> GetJsonWebKeySetAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult<JsonWebKeySet?>(null);

    public ValueTask<ImmutableArray<string>> GetPermissionsAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Permissions(application));

    public ValueTask<ImmutableArray<string>> GetPostLogoutRedirectUrisAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableArray<string>.Empty);

    public ValueTask<ImmutableDictionary<string, JsonElement>> GetPropertiesAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableDictionary<string, JsonElement>.Empty);

    public ValueTask<ImmutableArray<string>> GetRedirectUrisAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult(application.Client.Info.RedirectUris.ToImmutableArray());

    public ValueTask<ImmutableArray<string>> GetRequirementsAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult(PkceRequirement);

    public ValueTask<ImmutableDictionary<string, string>> GetSettingsAsync(OAuthApplication application, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableDictionary<string, string>.Empty);

    public IAsyncEnumerable<OAuthApplication> FindByRedirectUriAsync(string uri, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public IAsyncEnumerable<OAuthApplication> FindByPostLogoutRedirectUriAsync(string uri, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask<long> CountAsync(CancellationToken cancellationToken) => throw new NotSupportedException(ManagedElsewhere);

    public ValueTask<long> CountAsync<TResult>(Func<IQueryable<OAuthApplication>, IQueryable<TResult>> query, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask<TResult?> GetAsync<TState, TResult>(
        Func<IQueryable<OAuthApplication>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public IAsyncEnumerable<OAuthApplication> ListAsync(int? count, int? offset, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public IAsyncEnumerable<TResult> ListAsync<TState, TResult>(
        Func<IQueryable<OAuthApplication>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask<OAuthApplication> InstantiateAsync(CancellationToken cancellationToken) => throw new NotSupportedException(ManagedElsewhere);

    public ValueTask CreateAsync(OAuthApplication application, CancellationToken cancellationToken) => throw new NotSupportedException(ManagedElsewhere);

    public ValueTask UpdateAsync(OAuthApplication application, CancellationToken cancellationToken) => throw new NotSupportedException(ManagedElsewhere);

    public ValueTask DeleteAsync(OAuthApplication application, CancellationToken cancellationToken) => throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetApplicationTypeAsync(OAuthApplication application, string? type, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetClientIdAsync(OAuthApplication application, string? identifier, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetClientSecretAsync(OAuthApplication application, string? secret, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetClientTypeAsync(OAuthApplication application, string? type, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetConsentTypeAsync(OAuthApplication application, string? type, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetDisplayNameAsync(OAuthApplication application, string? name, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetDisplayNamesAsync(OAuthApplication application, ImmutableDictionary<CultureInfo, string> names, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetJsonWebKeySetAsync(OAuthApplication application, JsonWebKeySet? set, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetPermissionsAsync(OAuthApplication application, ImmutableArray<string> permissions, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetPostLogoutRedirectUrisAsync(OAuthApplication application, ImmutableArray<string> uris, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetPropertiesAsync(OAuthApplication application, ImmutableDictionary<string, JsonElement> properties, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetRedirectUrisAsync(OAuthApplication application, ImmutableArray<string> uris, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetRequirementsAsync(OAuthApplication application, ImmutableArray<string> requirements, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    public ValueTask SetSettingsAsync(OAuthApplication application, ImmutableDictionary<string, string> settings, CancellationToken cancellationToken) =>
        throw new NotSupportedException(ManagedElsewhere);

    private static ImmutableArray<string> Permissions(OAuthApplication application)
    {
        var scopes = OAuthScopes.Parse(application.Client.Info.Scopes);
        var permissions = ImmutableArray.CreateBuilder<string>();
        permissions.Add(OpenIddictConstants.Permissions.Endpoints.Authorization);
        permissions.Add(OpenIddictConstants.Permissions.Endpoints.Token);
        permissions.Add(OpenIddictConstants.Permissions.Endpoints.Revocation);
        permissions.Add(OpenIddictConstants.Permissions.GrantTypes.AuthorizationCode);
        permissions.Add(OpenIddictConstants.Permissions.ResponseTypes.Code);
        if (scopes.Contains(OAuthScopes.OfflineAccess, StringComparer.Ordinal))
        {
            permissions.Add(OpenIddictConstants.Permissions.GrantTypes.RefreshToken);
        }

        foreach (var scope in scopes)
        {
            permissions.Add(OpenIddictConstants.Permissions.Prefixes.Scope + scope);
        }

        return permissions.ToImmutable();
    }
}
