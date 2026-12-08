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

        var currentStep = TotpCodec.TimeStep(timeProvider.GetUtcNow());
        var used = await LastUsedStepAsync(turn.UserId, currentStep, GetLong(doc, "last_used_step"), cancellationToken);
        return used switch
        {
            UsedStep last when TotpCodec.MatchStep(secret, code, currentStep, last.Step) is { } step =>
                await VerifiedAfterClearingAsync(turn, new MfaVerified(turn.UserId, false, TotpFactor(turn.UserId, step)), cancellationToken),
            UsedStep => await RegisterFailureAsync(turn, cancellationToken),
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
        if (!RecoveryHashes(doc).Any(candidate => CryptoEquals(candidate, hash)))
        {
            return await RegisterFailureAsync(turn, cancellationToken);
        }

        var factor = RecoveryFactor(turn.UserId, hash);
        var redeemed = await ledger.RedeemedAsync(RedemptionKind.MfaFactor, [FactorKey(factor)], cancellationToken);
        return redeemed switch
        {
            IReadOnlySet<string> { Count: > 0 } => await RegisterFailureAsync(turn, cancellationToken),
            IReadOnlySet<string> => await VerifiedAfterClearingAsync(turn, new MfaVerified(turn.UserId, true, factor), cancellationToken),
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
