using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed partial class MfaStore
{
    private const int MaxCodeLength = 32;

    public async ValueTask<MfaVerifyOutcome> VerifyCodeAsync(string userId, string? code, CancellationToken cancellationToken)
    {
        if (code?.Trim() is not { Length: > 0 and <= MaxCodeLength } trimmed)
        {
            return new MfaCodeRejected("Enter an authenticator code or a recovery code.");
        }

        var found = await FindOneAsync(UserMfaCol, Eq("user_id", userId), cancellationToken);
        return found switch
        {
            StoredDocument doc when !GetBool(doc, "enabled") => new MfaNotEnabled(userId),
            StoredDocument => await VerifyUnlessLockedAsync(userId, trimmed, cancellationToken),
            NoMatch => new MfaNotEnabled(userId),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaVerifyOutcome> VerifyUnlessLockedAsync(string userId, string code, CancellationToken cancellationToken)
    {
        var turn = await failures.EnterAsync(userId, FailureScope.Mfa, cancellationToken);
        return turn switch
        {
            FailureTurn open => await VerifyInTurnAsync(open, code, cancellationToken),
            FailureLocked locked => new MfaLocked(userId, locked.RetryAt),
            FailureTurnBusy busy => new MfaBusy(busy.RetryAfter),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaVerifyOutcome> VerifyInTurnAsync(FailureTurn turn, string code, CancellationToken cancellationToken)
    {
        await using (turn)
        {
            var current = await FindOneAsync(UserMfaCol, Eq("user_id", turn.UserId), cancellationToken);
            return current switch
            {
                StoredDocument fresh when !GetBool(fresh, "enabled") => new MfaNotEnabled(turn.UserId),
                StoredDocument fresh when TotpCodec.IsTotpShape(code) => await VerifyTotpAsync(fresh, turn, code, cancellationToken),
                StoredDocument fresh => await VerifyRecoveryAsync(fresh, turn, code, cancellationToken),
                NoMatch => new MfaNotEnabled(turn.UserId),
                SystemStorageError s => s,
            };
        }
    }

    public async ValueTask<MfaDisableOutcome> DisableAsync(string userId, CancellationToken cancellationToken)
    {
        var revoked = await PurgeAsync(ChallengesCol, Eq("user_id", userId), cancellationToken);
        if (revoked is SystemStorageError revokeFailure)
        {
            return revokeFailure;
        }

        var purged = await PurgeAsync(UserMfaCol, Eq("user_id", userId), cancellationToken);
        return purged switch
        {
            int => new MfaDisabledResponse(false),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaVerifyOutcome> VerifyTotpAsync(StoredDocument doc, FailureTurn turn, string code, CancellationToken cancellationToken)
    {
        if (DecryptSecret(doc) is not { } secret)
        {
            return new SystemStorageError("Stored MFA secret could not be decrypted.");
        }

        var now = timeProvider.GetUtcNow();
        if (TotpCodec.MatchStep(secret, code, TotpCodec.TimeStep(now), GetLong(doc, "last_used_step")) is not { } step)
        {
            return await RegisterFailureAsync(turn, cancellationToken);
        }

        var updated = await CompareAndSetAsync(UserMfaCol, doc, Payload(writer =>
        {
            writer.WriteNumber("last_used_step", step);
            writer.WriteString("updated_at", FormatTimestamp(now));
        }), cancellationToken);
        return updated switch
        {
            StoredDocument saved => await VerifiedAfterClearingAsync(turn, new MfaVerified(turn.UserId, false, RecoveryHashes(saved).Count, $"totp:{turn.UserId}:{step}"), cancellationToken),
            CasLost => new MfaCodeRejected("The authenticator code was already used."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaVerifyOutcome> VerifyRecoveryAsync(StoredDocument doc, FailureTurn turn, string code, CancellationToken cancellationToken)
    {
        if (TotpCodec.NormalizeRecoveryCode(code) is not { } normalized)
        {
            return await RegisterFailureAsync(turn, cancellationToken);
        }

        var hash = HashRecoveryCode(normalized);
        var hashes = RecoveryHashes(doc);
        var index = hashes.FindIndex(candidate => CryptoEquals(candidate, hash));
        if (index < 0)
        {
            return await RegisterFailureAsync(turn, cancellationToken);
        }

        hashes.RemoveAt(index);
        var updated = await CompareAndSetAsync(UserMfaCol, doc, Payload(writer =>
        {
            writer.WriteString("recovery_hashes_json", JsonSerializer.Serialize(hashes, ServerJson.Options));
            writer.WriteString("updated_at", FormatTimestamp(timeProvider.GetUtcNow()));
        }), cancellationToken);
        return updated switch
        {
            StoredDocument saved => await VerifiedAfterClearingAsync(turn, new MfaVerified(turn.UserId, true, RecoveryHashes(saved).Count, $"recovery:{turn.UserId}:{hash}"), cancellationToken),
            CasLost => new MfaCodeRejected("The recovery code was already used."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaPruneOutcome> PurgeAsync(string collection, FilterNode filter, CancellationToken cancellationToken)
    {
        var purged = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var found = await FindManyAsync(collection, filter, cancellationToken);
            if (found is SystemStorageError failure)
            {
                return failure;
            }

            var batch = found is IReadOnlyList<StoredDocument> docs ? docs : [];
            foreach (var doc in batch)
            {
                if (await RemoveAsync(collection, doc.Id, cancellationToken) is { } removeFailure)
                {
                    return removeFailure;
                }

                purged++;
            }

            if (batch.Count < PageSize)
            {
                return purged;
            }
        }

        return purged;
    }

    private static bool CryptoEquals(string left, string right) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(left),
            System.Text.Encoding.ASCII.GetBytes(right));
}
