using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AccountRecovered(int RevokedSessions);

public readonly union AccountRecoveryOutcome(AccountRecovered, SystemStorageError);

public sealed class AccountTakeoverRecovery(
    SystemStore systemStore,
    AuthStore authStore,
    MfaStore mfaStore,
    MemberCredentialOffboarding offboarding)
{
    public async ValueTask<AccountRecoveryOutcome> RevokeSessionsAsync(string userId, string? keepToken, CancellationToken cancellationToken)
    {
        var sessions = await systemStore.RevokeAllSessionsAsync(userId, keepToken, cancellationToken);
        if (sessions is SystemStorageError sessionFailure)
        {
            return sessionFailure;
        }

        var refresh = await authStore.RevokeUserRefreshTokensAsync(userId, cancellationToken);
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

    public async ValueTask<AccountRecoveryOutcome> RecoverAsync(HttpContext context, string userId, string? keepToken, CancellationToken cancellationToken)
    {
        var sessions = await RevokeSessionsAsync(userId, keepToken, cancellationToken);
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
