using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed partial class MfaStore
{
    public const int MaxConsecutiveFailures = 10;

    public const int MaxFailureRetries = 8;

    public static readonly TimeSpan LockoutBaseDelay = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan LockoutMaxDelay = TimeSpan.FromHours(24);

    private const string FailedAttemptsField = "failed_attempts";

    private const string LockedUntilField = "locked_until";

    private const string InvalidCodeMessage = "The code is invalid, expired or already used.";

    public static TimeSpan LockoutDelay(long failures)
    {
        var exponent = Math.Clamp(failures - MaxConsecutiveFailures, 0, 16);
        var seconds = LockoutBaseDelay.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, LockoutMaxDelay.TotalSeconds));
    }

    private DateTimeOffset? LockRetryAt(StoredDocument doc)
    {
        var until = GetOptionalTimestamp(doc, LockedUntilField);
        return until is { } lockedUntil && lockedUntil > timeProvider.GetUtcNow() ? lockedUntil : null;
    }

    private async ValueTask<MfaVerifyOutcome> RegisterFailureAsync(string userId, StoredDocument doc, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxFailureRetries; attempt++)
        {
            var failures = GetLong(doc, FailedAttemptsField) + 1;
            var lockedUntil = timeProvider.GetUtcNow().Add(LockoutDelay(failures));
            var updated = await CompareAndSetAsync(UserMfaCol, doc, Payload(writer =>
            {
                writer.WriteNumber(FailedAttemptsField, failures);
                if (failures >= MaxConsecutiveFailures)
                {
                    writer.WriteString(LockedUntilField, FormatTimestamp(lockedUntil));
                }
            }), cancellationToken);
            switch (updated)
            {
                case StoredDocument:
                    return failures >= MaxConsecutiveFailures ? new MfaLocked(userId, lockedUntil) : new MfaCodeRejected(InvalidCodeMessage);
                case CasLost:
                    var fresh = await FindOneAsync(UserMfaCol, Eq("user_id", userId), cancellationToken);
                    if (fresh is SystemStorageError refreshFailure)
                    {
                        return refreshFailure;
                    }

                    if (fresh is not StoredDocument current)
                    {
                        return new MfaNotEnabled(userId);
                    }

                    doc = current;
                    break;
                case SystemStorageError failure:
                    return failure;
            }
        }

        return new MfaCodeRejected(InvalidCodeMessage);
    }

    private static void WriteClearedLockout(Utf8JsonWriter writer)
    {
        writer.WriteNumber(FailedAttemptsField, 0L);
        writer.WriteNull(LockedUntilField);
    }
}
