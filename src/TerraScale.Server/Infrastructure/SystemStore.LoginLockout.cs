using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal const string FailedLoginAttemptsField = "failed_login_attempts";

    internal const string LoginLockedUntilField = "login_locked_until";

    private async ValueTask<AccountLoginOutcome> VerifyUnlessLockedAsync(StoredDocument userDoc, string password, CancellationToken cancellationToken)
    {
        var turn = await authFailures.EnterAsync(userDoc.Id, FailureScope.Login, cancellationToken);
        return turn switch
        {
            FailureTurn open => await VerifyInTurnAsync(open, userDoc, password, cancellationToken),
            FailureLocked locked => new AccountLocked(locked.RetryAt),
            FailureTurnBusy busy => new AuthThrottled(busy.RetryAfter),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AccountLoginOutcome> VerifyInTurnAsync(FailureTurn turn, StoredDocument userDoc, string password, CancellationToken cancellationToken)
    {
        await using (turn)
        {
            return await VerifyLoginPasswordAsync(userDoc, password, turn, cancellationToken);
        }
    }

    private static async ValueTask<AccountLoginOutcome> RegisterLoginFailureAsync(FailureTurn turn, CancellationToken cancellationToken)
    {
        var recorded = await turn.RecordFailureAsync(cancellationToken);
        return recorded switch
        {
            FailureState { RetryAt: { } retryAt } => new AccountLocked(retryAt),
            FailureState => new SystemValidation("Invalid email or password."),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<AccountLoginOutcome> AdmitAsync(StoredDocument userDoc, FailureTurn turn, CancellationToken cancellationToken)
    {
        var cleared = await turn.RecordSuccessAsync(cancellationToken);
        return cleared is { } failure ? failure : ToUserInfo(userDoc);
    }

    private static Dictionary<string, object?> LegacyLockoutCleared() => new()
    {
        [FailedLoginAttemptsField] = 0L,
        [LoginLockedUntilField] = null,
    };
}
