using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed partial class MfaStore
{
    private const string FailedAttemptsField = "failed_attempts";

    private const string LockedUntilField = "locked_until";

    private const string InvalidCodeMessage = "The code is invalid, expired or already used.";

    private async ValueTask<MfaVerifyOutcome> RegisterFailureAsync(string userId, CancellationToken cancellationToken)
    {
        var recorded = await failures.RecordAsync(userId, FailureScope.Mfa, cancellationToken);
        return recorded switch
        {
            FailureState { RetryAt: { } retryAt } => new MfaLocked(userId, retryAt),
            FailureState => new MfaCodeRejected(InvalidCodeMessage),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaVerifyOutcome> VerifiedAfterClearingAsync(string userId, FailureState observed, MfaVerified verified, CancellationToken cancellationToken)
    {
        var cleared = await failures.ClearAsync(userId, FailureScope.Mfa, observed, cancellationToken);
        return cleared is { } failure ? failure : verified;
    }
}
