using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed partial class MfaStore
{
    private const string FailedAttemptsField = "failed_attempts";

    private const string LockedUntilField = "locked_until";

    private const string InvalidCodeMessage = "The code is invalid, expired or already used.";

    private static async ValueTask<MfaVerifyOutcome> RegisterFailureAsync(FailureTurn turn, CancellationToken cancellationToken)
    {
        var recorded = await turn.RecordFailureAsync(cancellationToken);
        return recorded switch
        {
            FailureState { RetryAt: { } retryAt } => new MfaLocked(turn.UserId, retryAt),
            FailureState => new MfaCodeRejected(InvalidCodeMessage),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<MfaVerifyOutcome> VerifiedAfterClearingAsync(FailureTurn turn, MfaVerified verified, CancellationToken cancellationToken)
    {
        var cleared = await turn.RecordSuccessAsync(cancellationToken);
        return cleared is { } failure ? failure : verified;
    }
}
