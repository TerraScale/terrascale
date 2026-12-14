using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using OpenIddict.Abstractions;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed class TerraScaleScopeStore : IOpenIddictScopeStore<OAuthScope>
{
    private const string FixedCatalog = "TerraScale OAuth scopes are a fixed catalog.";

    public static readonly ImmutableArray<OAuthScope> Catalog =
    [
        new(OAuthScopes.OpenId, "Account ID", "Identify you by your TerraScale account ID"),
        new(OAuthScopes.Profile, "Profile", "Read your display name"),
        new(OAuthScopes.Email, "Email", "Read your email address and whether it is verified"),
        new(OAuthScopes.OfflineAccess, "Offline access", "Keep access to these permissions after you close the app"),
    ];

    public ValueTask<long> CountAsync(CancellationToken cancellationToken) => ValueTask.FromResult((long)Catalog.Length);

    public ValueTask<long> CountAsync<TResult>(Func<IQueryable<OAuthScope>, IQueryable<TResult>> query, CancellationToken cancellationToken) =>
        ValueTask.FromResult((long)query(Catalog.AsQueryable()).Count());

    public ValueTask<OAuthScope?> FindByIdAsync(string identifier, CancellationToken cancellationToken) =>
        FindByNameAsync(identifier, cancellationToken);

    public ValueTask<OAuthScope?> FindByNameAsync(string name, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Catalog.FirstOrDefault(scope => string.Equals(scope.Name, name, StringComparison.Ordinal)));

    public IAsyncEnumerable<OAuthScope> FindByNamesAsync(ImmutableArray<string> names, CancellationToken cancellationToken) =>
        Catalog.Where(scope => names.Contains(scope.Name, StringComparer.Ordinal)).ToAsyncEnumerable();

    public IAsyncEnumerable<OAuthScope> FindByResourceAsync(string resource, CancellationToken cancellationToken) =>
        AsyncEnumerable.Empty<OAuthScope>();

    public ValueTask<TResult?> GetAsync<TState, TResult>(
        Func<IQueryable<OAuthScope>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(query(Catalog.AsQueryable(), state).FirstOrDefault());

    public ValueTask<string?> GetDescriptionAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(scope.Description);

    public ValueTask<ImmutableDictionary<CultureInfo, string>> GetDescriptionsAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableDictionary<CultureInfo, string>.Empty);

    public ValueTask<string?> GetDisplayNameAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(scope.DisplayName);

    public ValueTask<ImmutableDictionary<CultureInfo, string>> GetDisplayNamesAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableDictionary<CultureInfo, string>.Empty);

    public ValueTask<string?> GetIdAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(scope.Name);

    public ValueTask<string?> GetNameAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(scope.Name);

    public ValueTask<ImmutableDictionary<string, JsonElement>> GetPropertiesAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableDictionary<string, JsonElement>.Empty);

    public ValueTask<ImmutableArray<string>> GetResourcesAsync(OAuthScope scope, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ImmutableArray<string>.Empty);

    public IAsyncEnumerable<OAuthScope> ListAsync(int? count, int? offset, CancellationToken cancellationToken) =>
        Catalog.Skip(offset ?? 0).Take(count ?? Catalog.Length).ToAsyncEnumerable();

    public IAsyncEnumerable<TResult> ListAsync<TState, TResult>(
        Func<IQueryable<OAuthScope>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        query(Catalog.AsQueryable(), state).ToAsyncEnumerable();

    public ValueTask<OAuthScope> InstantiateAsync(CancellationToken cancellationToken) => throw new NotSupportedException(FixedCatalog);

    public ValueTask CreateAsync(OAuthScope scope, CancellationToken cancellationToken) => throw new NotSupportedException(FixedCatalog);

    public ValueTask UpdateAsync(OAuthScope scope, CancellationToken cancellationToken) => throw new NotSupportedException(FixedCatalog);

    public ValueTask DeleteAsync(OAuthScope scope, CancellationToken cancellationToken) => throw new NotSupportedException(FixedCatalog);

    public ValueTask SetDescriptionAsync(OAuthScope scope, string? description, CancellationToken cancellationToken) =>
        throw new NotSupportedException(FixedCatalog);

    public ValueTask SetDescriptionsAsync(OAuthScope scope, ImmutableDictionary<CultureInfo, string> descriptions, CancellationToken cancellationToken) =>
        throw new NotSupportedException(FixedCatalog);

    public ValueTask SetDisplayNameAsync(OAuthScope scope, string? name, CancellationToken cancellationToken) =>
        throw new NotSupportedException(FixedCatalog);

    public ValueTask SetDisplayNamesAsync(OAuthScope scope, ImmutableDictionary<CultureInfo, string> names, CancellationToken cancellationToken) =>
        throw new NotSupportedException(FixedCatalog);

    public ValueTask SetNameAsync(OAuthScope scope, string? name, CancellationToken cancellationToken) =>
        throw new NotSupportedException(FixedCatalog);

    public ValueTask SetPropertiesAsync(OAuthScope scope, ImmutableDictionary<string, JsonElement> properties, CancellationToken cancellationToken) =>
        throw new NotSupportedException(FixedCatalog);

    public ValueTask SetResourcesAsync(OAuthScope scope, ImmutableArray<string> resources, CancellationToken cancellationToken) =>
        throw new NotSupportedException(FixedCatalog);
}
