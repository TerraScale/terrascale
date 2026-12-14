using System.Collections.Immutable;
using System.Text.Json;
using OpenIddict.Abstractions;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed class TerraScaleAuthorizationStore(OAuthGrantStore grants) : IOpenIddictAuthorizationStore<OAuthAuthorization>
{
    private const string NotQueryable = "TerraScale OAuth authorizations do not support LINQ queries.";

    public async ValueTask<long> CountAsync(CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.CountAuthorizationsAsync(cancellationToken));

    public ValueTask<long> CountAsync<TResult>(Func<IQueryable<OAuthAuthorization>, IQueryable<TResult>> query, CancellationToken cancellationToken) =>
        throw new NotSupportedException(NotQueryable);

    public async ValueTask CreateAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        OAuthStoreResults.Saved(await grants.CreateAuthorizationAsync(authorization, cancellationToken));

    public async ValueTask DeleteAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        OAuthStoreResults.Deleted(await grants.DeleteAuthorizationAsync(authorization, cancellationToken));

    public async IAsyncEnumerable<OAuthAuthorization> FindAsync(
        string? subject,
        string? client,
        string? status,
        string? type,
        ImmutableArray<string>? scopes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var found = OAuthStoreResults.Authorizations(await grants.FindAuthorizationsAsync(new OAuthGrantFilter(subject, client, null, status, type), cancellationToken));
        foreach (var authorization in found)
        {
            if (scopes is not { } required || required.All(scope => authorization.Scopes.Contains(scope, StringComparer.Ordinal)))
            {
                yield return authorization;
            }
        }
    }

    public IAsyncEnumerable<OAuthAuthorization> FindByApplicationIdAsync(string identifier, CancellationToken cancellationToken) =>
        FindAsync(null, identifier, null, null, null, cancellationToken);

    public IAsyncEnumerable<OAuthAuthorization> FindBySubjectAsync(string subject, CancellationToken cancellationToken) =>
        FindAsync(subject, null, null, null, null, cancellationToken);

    public async ValueTask<OAuthAuthorization?> FindByIdAsync(string identifier, CancellationToken cancellationToken) =>
        OAuthStoreResults.Authorization(await grants.FindAuthorizationAsync(identifier, cancellationToken));

    public ValueTask<string?> GetApplicationIdAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.ApplicationId);

    public ValueTask<TResult?> GetAsync<TState, TResult>(
        Func<IQueryable<OAuthAuthorization>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(NotQueryable);

    public ValueTask<DateTimeOffset?> GetCreationDateAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.CreationDate);

    public ValueTask<string?> GetIdAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.Id);

    public ValueTask<ImmutableDictionary<string, JsonElement>> GetPropertiesAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.Properties);

    public ValueTask<ImmutableArray<string>> GetScopesAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.Scopes);

    public ValueTask<string?> GetStatusAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.Status);

    public ValueTask<string?> GetSubjectAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.Subject);

    public ValueTask<string?> GetTypeAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.FromResult(authorization.Type);

    public ValueTask<OAuthAuthorization> InstantiateAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new OAuthAuthorization());

    public async IAsyncEnumerable<OAuthAuthorization> ListAsync(
        int? count,
        int? offset,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var found = OAuthStoreResults.Authorizations(await grants.FindAuthorizationsAsync(new OAuthGrantFilter(), cancellationToken));
        foreach (var authorization in found.Skip(offset ?? 0).Take(count ?? int.MaxValue))
        {
            yield return authorization;
        }
    }

    public IAsyncEnumerable<TResult> ListAsync<TState, TResult>(
        Func<IQueryable<OAuthAuthorization>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(NotQueryable);

    public async ValueTask<long> PruneAsync(DateTimeOffset threshold, CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.PruneAuthorizationsAsync(threshold, cancellationToken));

    public async ValueTask<long> RevokeAsync(string? subject, string? client, string? status, string? type, CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.RevokeAuthorizationsAsync(new OAuthGrantFilter(subject, client, null, status, type), cancellationToken));

    public ValueTask<long> RevokeByApplicationIdAsync(string identifier, CancellationToken cancellationToken) =>
        RevokeAsync(null, identifier, null, null, cancellationToken);

    public ValueTask<long> RevokeBySubjectAsync(string subject, CancellationToken cancellationToken) =>
        RevokeAsync(subject, null, null, null, cancellationToken);

    public ValueTask SetApplicationIdAsync(OAuthAuthorization authorization, string? identifier, CancellationToken cancellationToken)
    {
        authorization.ApplicationId = identifier;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetCreationDateAsync(OAuthAuthorization authorization, DateTimeOffset? date, CancellationToken cancellationToken)
    {
        authorization.CreationDate = date;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetPropertiesAsync(OAuthAuthorization authorization, ImmutableDictionary<string, JsonElement> properties, CancellationToken cancellationToken)
    {
        authorization.Properties = properties;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetScopesAsync(OAuthAuthorization authorization, ImmutableArray<string> scopes, CancellationToken cancellationToken)
    {
        authorization.Scopes = scopes;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetStatusAsync(OAuthAuthorization authorization, string? status, CancellationToken cancellationToken)
    {
        authorization.Status = status;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetSubjectAsync(OAuthAuthorization authorization, string? subject, CancellationToken cancellationToken)
    {
        authorization.Subject = subject;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetTypeAsync(OAuthAuthorization authorization, string? type, CancellationToken cancellationToken)
    {
        authorization.Type = type;
        return ValueTask.CompletedTask;
    }

    public async ValueTask UpdateAsync(OAuthAuthorization authorization, CancellationToken cancellationToken) =>
        OAuthStoreResults.Saved(await grants.UpdateAuthorizationAsync(authorization, cancellationToken));
}
