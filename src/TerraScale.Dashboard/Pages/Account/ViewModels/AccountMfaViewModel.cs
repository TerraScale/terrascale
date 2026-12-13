using TerraScale.Dashboard.Pages.Account.Models;

namespace TerraScale.Dashboard.Pages.Account.ViewModels;

public static class AccountMfaViewModel
{
    public static async ValueTask<AccountCommandOutcome> SetupAsync(
        TerraScaleClient sdk,
        string userId,
        string? projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(userId);
        return await sdk.Auth.SetupMfaAsync(cancellationToken) switch
        {
            MfaSetup pending => new AccountMfaSetupOpened(new MfaSetupModalModel(
                pending,
                AccountRoutes.ActionUrl(AccountRoutes.MfaConfirmAction, projectId),
                AccountRoutes.Busy(userId, "mfa-confirm"))),
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> ConfirmAsync(
        TerraScaleClient sdk,
        string rawCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(rawCode);
        var code = NormalizeCode(rawCode);
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            return new AccountValidationFailed("Enter the 6-digit code from your authenticator app.");
        }

        return await sdk.Auth.ConfirmMfaAsync(code, cancellationToken) switch
        {
            MfaConfirmation => new AccountMutated(
                "Two-factor enabled",
                "Sign-in now requires a code from your authenticator app or a recovery code.",
                CloseMfaSetup: true),
            ApiFailure failure => new AccountApiFailed(failure, RefreshTab: false),
        };
    }

    public static async ValueTask<AccountCommandOutcome> DisableAsync(
        TerraScaleClient sdk,
        DisableMfaInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var code = NormalizeCode(input.Code);
        if (code.Length == 0)
        {
            return new AccountValidationFailed("Enter an authenticator code or a recovery code.");
        }

        return await sdk.Auth.DisableMfaAsync(input.Password.Length == 0 ? null : input.Password, code, cancellationToken) switch
        {
            MfaDisabled => new AccountMutated(
                "Two-factor disabled",
                "Sign-in no longer asks for an authenticator code.",
                AccountRoutes.MfaDisableFormId),
            ApiFailure failure => new AccountApiFailed(failure, RefreshTab: false),
        };
    }

    public static async ValueTask<AccountCommandOutcome> RegenerateRecoveryCodesAsync(
        TerraScaleClient sdk,
        DisableMfaInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var code = NormalizeCode(input.Code);
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            return new AccountValidationFailed("Enter the 6-digit code from your authenticator app.");
        }

        return await sdk.Auth.RegenerateMfaRecoveryCodesAsync(input.Password.Length == 0 ? null : input.Password, code, cancellationToken) switch
        {
            MfaRecoveryCodes rotated => new AccountMfaRecoveryOpened(new MfaRecoveryModalModel(rotated.RecoveryCodes)),
            ApiFailure failure => new AccountApiFailed(failure, RefreshTab: false),
        };
    }

    private static string NormalizeCode(string raw) =>
        string.Concat(raw.Where(static c => !char.IsWhiteSpace(c)));
}
