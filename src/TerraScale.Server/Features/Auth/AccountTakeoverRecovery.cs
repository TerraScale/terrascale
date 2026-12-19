using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Auth.Passkeys;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Features.Auth.OAuth;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AccountRecovered(int RevokedSessions);

public readonly union AccountRecoveryOutcome(AccountRecovered, SystemStorageError);

public sealed class AccountTakeoverRecovery(
    SystemStore systemStore,
    OAuthGrantStore grants,
    MfaStore mfaStore,
    MemberCredentialOffboarding offboarding,
    PasskeyStore? passkeyStore = null)
{
    public async ValueTask<AccountRecoveryOutcome> RevokeSessionsAsync(string userId, string? keepToken, CancellationToken cancellationToken)
    {
        var sessions = await systemStore.RevokeAllSessionsAsync(userId, keepToken, cancellationToken);
        return await CompleteRevocationAsync(userId, sessions, cancellationToken);
    }

    public async ValueTask<AccountRecoveryOutcome> AfterCutoffAsync(string userId, string? keepSessionId, CancellationToken cancellationToken)
    {
        var sessions = await systemStore.DeleteRevokedSessionsAsync(userId, keepSessionId, cancellationToken);
        return await CompleteRevocationAsync(userId, sessions, cancellationToken);
    }

    private async ValueTask<AccountRecoveryOutcome> CompleteRevocationAsync(string userId, SessionsRevokeAllOutcome sessions, CancellationToken cancellationToken)
    {
        if (sessions is SystemStorageError sessionFailure)
        {
            return sessionFailure;
        }

        var refresh = await grants.RevokeSubjectAsync(userId, cancellationToken);
        if (refresh is SystemStorageError refreshFailure)
        {
            return refreshFailure;
        }

        var challenges = await mfaStore.RevokeChallengesForUserAsync(userId, cancellationToken);
        if (challenges is SystemStorageError challengeFailure)
        {
            return challengeFailure;
        }

        return new AccountRecovered(sessions is int revoked ? revoked : 0);
    }

    public async ValueTask<AccountRecoveryOutcome> RecoverAsync(HttpContext context, string userId, string? keepSessionId, CancellationToken cancellationToken)
    {
        var sessions = await AfterCutoffAsync(userId, keepSessionId, cancellationToken);
        if (sessions is SystemStorageError sessionFailure)
        {
            return sessionFailure;
        }

        var mfa = await mfaStore.DisableAsync(userId, cancellationToken);
        if (mfa is SystemStorageError mfaFailure)
        {
            return mfaFailure;
        }

        if (passkeyStore is not null)
        {
            var passkeys = await PurgePasskeysAsync(passkeyStore, userId, cancellationToken);
            if (passkeys is { } passkeyFailure)
            {
                return passkeyFailure;
            }
        }

        var credentials = await offboarding.RevokeUnverifiedCredentialsAsync(context, userId, cancellationToken);
        if (credentials is SystemStorageError credentialFailure)
        {
            return credentialFailure;
        }

        return sessions;
    }

    private static async ValueTask<SystemStorageError?> PurgePasskeysAsync(PasskeyStore store, string userId, CancellationToken cancellationToken) =>
        await store.ListAsync(userId, cancellationToken) switch
        {
            IReadOnlyList<PasskeyInfo> items => await DeletePasskeysAsync(store, userId, items, cancellationToken),
            SystemStorageError failure => failure,
        };

    private static async ValueTask<SystemStorageError?> DeletePasskeysAsync(
        PasskeyStore store,
        string userId,
        IReadOnlyList<PasskeyInfo> passkeys,
        CancellationToken cancellationToken)
    {
        foreach (var passkey in passkeys)
        {
            SystemStorageError? failure = await store.DeleteAsync(userId, passkey.Id, cancellationToken) switch
            {
                bool => null,
                PasskeyNotFound => null,
                SystemStorageError storage => storage,
            };
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }
}
