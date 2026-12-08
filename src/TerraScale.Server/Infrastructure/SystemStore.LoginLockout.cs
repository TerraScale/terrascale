using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal const string FailedLoginAttemptsField = "failed_login_attempts";

    internal const string LoginLockedUntilField = "login_locked_until";

    private const string InvalidLoginMessage = "Invalid email or password.";

    private async ValueTask<AccountLoginOutcome> VerifyUnlessLockedAsync(StoredDocument userDoc, string email, string password, CancellationToken cancellationToken)
    {
        var turn = await authFailures.EnterLoginAsync(userDoc.Id, email, cancellationToken);
        return turn switch
        {
            FailureTurn open => await VerifyInTurnAsync(open, userDoc, email, password, cancellationToken),
            FailureLocked locked => new AccountLocked(locked.RetryAt),
            FailureTurnBusy busy => new AuthThrottled(busy.RetryAfter),
            SystemStorageError => FailClosed(email),
        };
    }

    private async ValueTask<AccountLoginOutcome> VerifyInTurnAsync(FailureTurn turn, StoredDocument userDoc, string email, string password, CancellationToken cancellationToken)
    {
        await using (turn)
        {
            return await VerifyLoginPasswordAsync(userDoc, email, password, turn, cancellationToken);
        }
    }

    private async ValueTask<AccountLoginOutcome> RejectUnknownAsync(string email, string password, CancellationToken cancellationToken)
    {
        var turn = await authFailures.EnterUnknownLoginAsync(email, cancellationToken);
        return turn switch
        {
            FailureTurn open => await RejectInTurnAsync(open, email, password, cancellationToken),
            FailureLocked locked => new AccountLocked(locked.RetryAt),
            FailureTurnBusy busy => new AuthThrottled(busy.RetryAfter),
            SystemStorageError => FailClosed(email),
        };
    }

    private async ValueTask<AccountLoginOutcome> RejectInTurnAsync(FailureTurn turn, string email, string password, CancellationToken cancellationToken)
    {
        await using (turn)
        {
            var verified = await crypto.VerifyPasswordAsync(string.Empty, password, cancellationToken);
            return verified switch
            {
                bool when authFailures.Unrecorded => FailClosed(email),
                bool => Counted(await turn.RecordGuessAsync(email, cancellationToken), email),
                PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
            };
        }
    }

    private async ValueTask<AccountLoginOutcome> RegisterLoginFailureAsync(FailureTurn turn, string email, CancellationToken cancellationToken) =>
        Counted(await turn.RecordFailureAsync(cancellationToken), email);

    private AccountLoginOutcome Counted(FailureStateOutcome recorded, string email) => recorded switch
    {
        FailureState { RetryAt: { } retryAt } => new AccountLocked(retryAt),
        FailureState => new SystemValidation(InvalidLoginMessage),
        SystemStorageError => FailClosed(email),
    };

    private async ValueTask<AccountLoginOutcome> AdmitAsync(StoredDocument userDoc, string email, FailureTurn turn, CancellationToken cancellationToken)
    {
        if (await turn.RecordSuccessAsync(authFailures.GuessesPending(email), cancellationToken) is not null)
        {
            return FailClosed(email);
        }

        authFailures.ForgetGuesses(email);
        return ToUserInfo(userDoc);
    }

    private AccountLoginOutcome FailClosed(string email)
    {
        if (authFailures.RecordUnrecorded(email).RetryAt is { } retryAt)
        {
            return new AccountLocked(retryAt);
        }

        return new AuthBusy(AuthFailures.UnrecordedRetryAfter);
    }

    private static Dictionary<string, object?> LegacyLockoutCleared() => new()
    {
        [FailedLoginAttemptsField] = 0L,
        [LoginLockedUntilField] = null,
    };
}
