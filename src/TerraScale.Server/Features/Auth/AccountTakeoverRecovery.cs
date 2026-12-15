using TerraScale.Server.Features.Auth.Mfa;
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
    MemberCredentialOffboarding offboarding)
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

        var credentials = await offboarding.RevokeUnverifiedCredentialsAsync(context, userId, cancellationToken);
        if (credentials is SystemStorageError credentialFailure)
        {
            return credentialFailure;
        }

        return sessions;
    }
}
