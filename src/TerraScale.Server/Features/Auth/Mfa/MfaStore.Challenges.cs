using System.Globalization;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed partial class MfaStore
{
    public const int MaxChallengeAttempts = 5;

    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    private const string EngineTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
    private const int MaxChallengeTokenLength = 128;

    private const int MaxReserveRetries = 4;

    public async ValueTask<MfaChallengeCreateOutcome> CreateChallengeAsync(string userId, CancellationToken cancellationToken)
    {
        var purged = await PurgeAsync(ChallengesCol, Eq("user_id", userId), cancellationToken);
        if (purged is SystemStorageError purgeFailure)
        {
            return purgeFailure;
        }

        var token = crypto.GenerateSecretToken("ts_mfa");
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.Add(ChallengeLifetime);
        var inserted = await InsertAsync(ChallengesCol, Payload(writer =>
        {
            writer.WriteString("token_hash", TotpCodec.HashChallengeToken(token));
            writer.WriteString("user_id", userId);
            writer.WriteString("expires_at", FormatTimestamp(expiresAt));
            writer.WriteNumber("failed_attempts", 0L);
            writer.WriteString("created_at", FormatTimestamp(now));
        }), cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedMfaChallenge(token, expiresAt),
            CasLost => new SystemStorageError("MFA challenge token collided. Retry sign-in."),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<MfaChallengeLookupOutcome> ReserveChallengeAttemptAsync(string? token, CancellationToken cancellationToken)
    {
        if (token?.Trim() is not { Length: > 0 and <= MaxChallengeTokenLength } trimmed)
        {
            return new MfaChallengeInvalid("challengeToken is required.");
        }

        var hash = TotpCodec.HashChallengeToken(trimmed);
        for (var attempt = 0; attempt < MaxReserveRetries; attempt++)
        {
            var found = await FindOneAsync(ChallengesCol, Eq("token_hash", hash), cancellationToken);
            switch (found)
            {
                case NoMatch:
                    return new MfaChallengeInvalid("The sign-in challenge is invalid. Sign in again.");
                case SystemStorageError s:
                    return s;
                case StoredDocument doc:
                    var validated = ValidateChallenge(doc);
                    if (validated is not MfaChallengeGrant grant)
                    {
                        return validated;
                    }

                    var enrollment = await FindOneAsync(UserMfaCol, Eq("user_id", grant.UserId), cancellationToken);
                    switch (enrollment)
                    {
                        case SystemStorageError lockFailure:
                            return lockFailure;
                        case StoredDocument record when LockRetryAt(record) is { } retryAt:
                            return new MfaLocked(grant.UserId, retryAt);
                    }

                    var reserved = await CompareAndSetAsync(ChallengesCol, grant.ChallengeId, grant.UpdatedAt, Payload(writer =>
                        writer.WriteNumber(FailedAttemptsField, grant.FailedAttempts + 1)), cancellationToken);
                    switch (reserved)
                    {
                        case StoredDocument updated:
                            return new MfaChallengeGrant(updated.Id, grant.UserId, updated.UpdatedAt, grant.FailedAttempts + 1);
                        case CasLost:
                            continue;
                        case SystemStorageError s:
                            return s;
                    }

                    break;
            }
        }

        return new MfaChallengeInvalid("The sign-in challenge changed concurrently. Retry once.");
    }

    public async ValueTask<MfaChallengeConsumeOutcome> ConsumeChallengeAsync(MfaChallengeGrant grant, CancellationToken cancellationToken)
    {
        var consumed = await CompareAndSetAsync(ChallengesCol, grant.ChallengeId, grant.UpdatedAt, Payload(writer =>
            writer.WriteString("used_at", FormatTimestamp(timeProvider.GetUtcNow()))), cancellationToken);
        return consumed switch
        {
            StoredDocument => new MfaChallengeConsumed(grant.UserId),
            CasLost => new MfaChallengeInvalid("The sign-in challenge was already used. Sign in again."),
            SystemStorageError s => s,
        };
    }

    public ValueTask<MfaPruneOutcome> RevokeChallengesForUserAsync(string userId, CancellationToken cancellationToken) =>
        PurgeAsync(ChallengesCol, Eq("user_id", userId), cancellationToken);

    public async ValueTask<MfaPruneOutcome> PruneExpiredChallengesAsync(CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().UtcDateTime.ToString(EngineTimestampFormat, CultureInfo.InvariantCulture);
        var expired = new FilterNode(FilterOperator.Lt, "expires_at", JsonSerializer.SerializeToElement(cutoff, ServerJson.Options));
        return await PurgeAsync(ChallengesCol, expired, cancellationToken);
    }

    private MfaChallengeLookupOutcome ValidateChallenge(StoredDocument doc)
    {
        if (GetOptionalTimestamp(doc, "used_at") is not null)
        {
            return new MfaChallengeInvalid("The sign-in challenge was already used. Sign in again.");
        }

        if (GetOptionalTimestamp(doc, "expires_at") is not { } expiresAt || expiresAt <= timeProvider.GetUtcNow())
        {
            return new MfaChallengeInvalid("The sign-in challenge expired. Sign in again.");
        }

        var attempts = GetLong(doc, "failed_attempts");
        if (attempts >= MaxChallengeAttempts)
        {
            return new MfaChallengeInvalid("Too many invalid codes for this sign-in. Sign in again.");
        }

        return new MfaChallengeGrant(doc.Id, GetString(doc, "user_id"), doc.UpdatedAt, attempts);
    }
}
