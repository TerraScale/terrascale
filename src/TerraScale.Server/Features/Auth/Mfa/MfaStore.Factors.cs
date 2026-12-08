using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed partial class MfaStore
{
    public static readonly TimeSpan FactorReplayLifetime = TimeSpan.FromSeconds(90);

    private readonly record struct UsedStep(long Step);

    private readonly union UsedStepOutcome(UsedStep, SystemStorageError);

    public Redemption FactorRedemption(MfaVerified factor, string result) =>
        new(
            RedemptionKind.MfaFactor,
            FactorKey(factor.Factor),
            factor.UserId,
            result,
            null,
            factor.UsedRecoveryCode ? AuthLedger.NeverExpires : timeProvider.GetUtcNow().Add(FactorReplayLifetime));

    private string FactorKey(string factor) => ledger.TokenKey("mfa-factor", factor);

    private static string TotpFactor(string userId, long step) => $"totp:{userId}:{step}";

    private static string RecoveryFactor(string userId, string recoveryHash) => $"recovery:{userId}:{recoveryHash}";

    private async ValueTask<UsedStepOutcome> LastUsedStepAsync(string userId, long currentStep, long confirmedStep, CancellationToken cancellationToken)
    {
        var steps = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var delta = -TotpCodec.StepWindow; delta <= TotpCodec.StepWindow; delta++)
        {
            steps[FactorKey(TotpFactor(userId, currentStep + delta))] = currentStep + delta;
        }

        var redeemed = await ledger.RedeemedAsync(RedemptionKind.MfaFactor, steps.Keys, cancellationToken);
        return redeemed switch
        {
            IReadOnlySet<string> used => new UsedStep(steps.Where(step => used.Contains(step.Key)).Select(static step => step.Value).Append(confirmedStep).Max()),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaStatusOutcome> EnabledStatusAsync(StoredDocument doc, CancellationToken cancellationToken)
    {
        var userId = GetString(doc, "user_id");
        var keys = RecoveryHashes(doc).Select(hash => FactorKey(RecoveryFactor(userId, hash))).ToArray();
        var redeemed = await ledger.RedeemedAsync(RedemptionKind.MfaFactor, keys, cancellationToken);
        return redeemed switch
        {
            IReadOnlySet<string> used => new MfaStatusResponse(true, keys.Count(key => !used.Contains(key)), GetOptionalTimestamp(doc, "enabled_at")),
            SystemStorageError s => s,
        };
    }
}
