using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class AuthStore
{
    private const int MaxSocialIdentities = 16;

    private readonly KeyedGatePool _socialGates = new(StringComparer.Ordinal);

    public void Dispose() => _socialGates.Dispose();

    public async ValueTask<SocialIdentityListOutcome> ListSocialIdentitiesAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await SocialIdentityDocsAsync(userId, cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> docs => (IReadOnlyList<SocialIdentityInfo>)
            [
                .. docs
                    .Select(static doc => new SocialIdentityInfo(GetString(doc, "provider"), GetString(doc, "email"), doc.CreatedAt))
                    .OrderBy(static identity => identity.Provider, StringComparer.Ordinal),
            ],
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SocialUnlinkOutcome> UnlinkSocialIdentityAsync(string userId, string provider, CancellationToken cancellationToken)
    {
        await using var lease = await _socialGates.AcquireAsync(userId, cancellationToken);
        var found = await SocialIdentityDocsAsync(userId, cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> docs => await UnlinkFromAsync(userId, provider, docs, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialUnlinkOutcome> UnlinkFromAsync(
        string userId,
        string provider,
        IReadOnlyList<StoredDocument> docs,
        CancellationToken cancellationToken)
    {
        var target = docs.FirstOrDefault(doc => string.Equals(GetString(doc, "provider"), provider, StringComparison.Ordinal));
        if (target is null)
        {
            return new SocialIdentityNotLinked(provider);
        }

        var hasAlternative = docs.Any(doc => doc.Id != target.Id && IsSocialProviderConfigured(GetString(doc, "provider")));
        var user = await engine.GetDocumentAsync(SystemDb, UsersCol, userId, cancellationToken: cancellationToken);
        return user switch
        {
            StoredDocument doc when GetOptionalString(doc, "password_hash") is not { Length: > 0 } && !hasAlternative => new SocialLastAuthMethod(provider),
            StoredDocument => await RemoveIdentityAsync(target, provider, cancellationToken),
            DocumentNotFound => new UserNotFound(userId),
            EngineValidationFailure => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private bool IsSocialProviderConfigured(string provider) =>
        (provider == SocialAuthAdapter.Google && config.Google.IsConfigured)
        || (provider == SocialAuthAdapter.GitHub && config.GitHub.IsConfigured);

    private async ValueTask<SocialUnlinkOutcome> RemoveIdentityAsync(StoredDocument target, string provider, CancellationToken cancellationToken)
    {
        var removed = await RemoveAsync(SocialAccountsCol, target.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => new SocialIdentityUnlinkedResponse(provider, true),
            DocumentNotFound => new SocialIdentityNotLinked(provider),
            SystemStorageError s => s,
        };
    }

    private ValueTask<FindManyResult> SocialIdentityDocsAsync(string userId, CancellationToken cancellationToken) =>
        FindManyAsync(
            SocialAccountsCol,
            new QueryRequest(Where: Eq("user_id", userId), Select: ["provider", "email"], Limit: MaxSocialIdentities, IncludeTotal: false),
            cancellationToken);
}
