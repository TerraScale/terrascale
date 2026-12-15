using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenIddict.Abstractions;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed class TerraScaleTokenStore(OAuthGrantStore grants) : IOpenIddictTokenStore<OAuthToken>
{
    private const string NotQueryable = "TerraScale OAuth tokens do not support LINQ queries.";

    public async ValueTask<long> CountAsync(CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.CountTokensAsync(cancellationToken));

    public ValueTask<long> CountAsync<TResult>(Func<IQueryable<OAuthToken>, IQueryable<TResult>> query, CancellationToken cancellationToken) =>
        throw new NotSupportedException(NotQueryable);

    public async ValueTask CreateAsync(OAuthToken token, CancellationToken cancellationToken) =>
        OAuthStoreResults.Saved(await grants.CreateTokenAsync(token, cancellationToken));

    public async ValueTask DeleteAsync(OAuthToken token, CancellationToken cancellationToken) =>
        OAuthStoreResults.Deleted(await grants.DeleteTokenAsync(token, cancellationToken));

    public IAsyncEnumerable<OAuthToken> FindAsync(string? subject, string? client, string? status, string? type, CancellationToken cancellationToken) =>
        StreamAsync(new OAuthGrantFilter(subject, client, null, status, type), cancellationToken);

    public IAsyncEnumerable<OAuthToken> FindByApplicationIdAsync(string identifier, CancellationToken cancellationToken) =>
        StreamAsync(new OAuthGrantFilter(ApplicationId: identifier), cancellationToken);

    public IAsyncEnumerable<OAuthToken> FindByAuthorizationIdAsync(string identifier, CancellationToken cancellationToken) =>
        StreamAsync(new OAuthGrantFilter(AuthorizationId: identifier), cancellationToken);

    public IAsyncEnumerable<OAuthToken> FindBySubjectAsync(string subject, CancellationToken cancellationToken) =>
        StreamAsync(new OAuthGrantFilter(Subject: subject), cancellationToken);

    public async ValueTask<OAuthToken?> FindByIdAsync(string identifier, CancellationToken cancellationToken) =>
        OAuthStoreResults.Token(await grants.FindTokenAsync(identifier, cancellationToken));

    public async ValueTask<OAuthToken?> FindByReferenceIdAsync(string identifier, CancellationToken cancellationToken) =>
        OAuthStoreResults.Token(await grants.FindTokenByReferenceAsync(identifier, cancellationToken));

    public ValueTask<string?> GetApplicationIdAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.ApplicationId);

    public ValueTask<TResult?> GetAsync<TState, TResult>(
        Func<IQueryable<OAuthToken>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(NotQueryable);

    public ValueTask<string?> GetAuthorizationIdAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.AuthorizationId);

    public ValueTask<DateTimeOffset?> GetCreationDateAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.CreationDate);

    public ValueTask<DateTimeOffset?> GetExpirationDateAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.ExpirationDate);

    public ValueTask<string?> GetIdAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.Id);

    public ValueTask<string?> GetPayloadAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.Payload);

    public ValueTask<ImmutableDictionary<string, JsonElement>> GetPropertiesAsync(OAuthToken token, CancellationToken cancellationToken) =>
        ValueTask.FromResult(token.Properties);

    public ValueTask<DateTimeOffset?> GetRedemptionDateAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.RedemptionDate);

    public ValueTask<string?> GetReferenceIdAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.ReferenceId);

    public ValueTask<string?> GetStatusAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.Status);

    public ValueTask<string?> GetSubjectAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.Subject);

    public ValueTask<string?> GetTypeAsync(OAuthToken token, CancellationToken cancellationToken) => ValueTask.FromResult(token.Type);

    public ValueTask<OAuthToken> InstantiateAsync(CancellationToken cancellationToken) => ValueTask.FromResult(new OAuthToken());

    public async IAsyncEnumerable<OAuthToken> ListAsync(int? count, int? offset, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var found = OAuthStoreResults.Tokens(await grants.FindTokensAsync(new OAuthGrantFilter(), cancellationToken));
        foreach (var token in found.Skip(offset ?? 0).Take(count ?? int.MaxValue))
        {
            yield return token;
        }
    }

    public IAsyncEnumerable<TResult> ListAsync<TState, TResult>(
        Func<IQueryable<OAuthToken>, TState, IQueryable<TResult>> query,
        TState state,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(NotQueryable);

    public async ValueTask<long> PruneAsync(DateTimeOffset threshold, CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.PruneTokensAsync(threshold, cancellationToken));

    public async ValueTask<long> RevokeAsync(string? subject, string? client, string? status, string? type, CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.RevokeTokensAsync(new OAuthGrantFilter(subject, client, null, status, type), cancellationToken));

    public async ValueTask<long> RevokeByApplicationIdAsync(string identifier, CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.RevokeTokensAsync(new OAuthGrantFilter(ApplicationId: identifier), cancellationToken));

    public async ValueTask<long> RevokeByAuthorizationIdAsync(string identifier, CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.RevokeTokensAsync(new OAuthGrantFilter(AuthorizationId: identifier), cancellationToken));

    public async ValueTask<long> RevokeBySubjectAsync(string subject, CancellationToken cancellationToken) =>
        OAuthStoreResults.Count(await grants.RevokeTokensAsync(new OAuthGrantFilter(Subject: subject), cancellationToken));

    public ValueTask SetApplicationIdAsync(OAuthToken token, string? identifier, CancellationToken cancellationToken)
    {
        token.ApplicationId = identifier;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetAuthorizationIdAsync(OAuthToken token, string? identifier, CancellationToken cancellationToken)
    {
        token.AuthorizationId = identifier;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetCreationDateAsync(OAuthToken token, DateTimeOffset? date, CancellationToken cancellationToken)
    {
        token.CreationDate = date;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetExpirationDateAsync(OAuthToken token, DateTimeOffset? date, CancellationToken cancellationToken)
    {
        token.ExpirationDate = date;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetPayloadAsync(OAuthToken token, string? payload, CancellationToken cancellationToken)
    {
        token.Payload = payload;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetPropertiesAsync(OAuthToken token, ImmutableDictionary<string, JsonElement> properties, CancellationToken cancellationToken)
    {
        token.Properties = properties;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetRedemptionDateAsync(OAuthToken token, DateTimeOffset? date, CancellationToken cancellationToken)
    {
        token.RedemptionDate = date;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetReferenceIdAsync(OAuthToken token, string? identifier, CancellationToken cancellationToken)
    {
        token.ReferenceId = identifier;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetStatusAsync(OAuthToken token, string? status, CancellationToken cancellationToken)
    {
        token.Status = status;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetSubjectAsync(OAuthToken token, string? subject, CancellationToken cancellationToken)
    {
        token.Subject = subject;
        return ValueTask.CompletedTask;
    }

    public ValueTask SetTypeAsync(OAuthToken token, string? type, CancellationToken cancellationToken)
    {
        token.Type = type;
        return ValueTask.CompletedTask;
    }

    public async ValueTask UpdateAsync(OAuthToken token, CancellationToken cancellationToken) =>
        OAuthStoreResults.Saved(await grants.UpdateTokenAsync(token, cancellationToken));

    private async IAsyncEnumerable<OAuthToken> StreamAsync(OAuthGrantFilter filter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var token in OAuthStoreResults.Tokens(await grants.FindTokensAsync(filter, cancellationToken)))
        {
            yield return token;
        }
    }
}
