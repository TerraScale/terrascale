using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal const string FailedLoginAttemptsField = "failed_login_attempts";

    internal const string LoginLockedUntilField = "login_locked_until";

    private async ValueTask<AccountLoginOutcome> VerifyUnlessLockedAsync(StoredDocument userDoc, string password, CancellationToken cancellationToken)
    {
        var state = await authFailures.CheckAsync(userDoc.Id, FailureScope.Login, cancellationToken);
        return state switch
        {
            FailureState { RetryAt: { } retryAt } => new AccountLocked(retryAt),
            FailureState open => await VerifyLoginPasswordAsync(userDoc, password, open, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AccountLoginOutcome> RegisterLoginFailureAsync(string userId, CancellationToken cancellationToken)
    {
        var recorded = await authFailures.RecordAsync(userId, FailureScope.Login, cancellationToken);
        return recorded switch
        {
            FailureState { RetryAt: { } retryAt } => new AccountLocked(retryAt),
            FailureState => new SystemValidation("Invalid email or password."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AccountLoginOutcome> AdmitAsync(StoredDocument userDoc, FailureState observed, CancellationToken cancellationToken)
    {
        var cleared = await authFailures.ClearAsync(userDoc.Id, FailureScope.Login, observed, cancellationToken);
        return cleared is { } failure ? failure : ToUserInfo(userDoc);
    }
}
