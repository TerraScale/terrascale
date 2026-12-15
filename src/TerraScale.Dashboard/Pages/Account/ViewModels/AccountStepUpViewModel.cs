using System.Text.Json;
using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.ViewModels;

public static class AccountStepUpViewModel
{
    public static AccountStepUpModel Model(
        string section,
        GetStepUpRequirementsOutcome requirements,
        SocialIdentityList? social,
        string? projectId,
        AccountStepUpRefused? refused) =>
        new(
            section,
            requirements switch
            {
                AccountStepUpRequirements known => known,
                ApiFailure => null,
            },
            social is null ? [] : [.. social.Items.Select(static item => item.Provider).Intersect(social.AvailableProviders, StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            AccountRoutes.PageUrl(projectId),
            refused is { } failed && failed.Section == section ? failed.Error : null);

    public static async ValueTask<AccountCommandOutcome> DeleteAccountAsync(
        TerraScaleClient sdk,
        DeleteAccountInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!string.Equals(input.Confirmation.Trim(), input.AccountEmail.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Invalid(AccountRoutes.DeleteSection, "Type your account email exactly to confirm deletion.");
        }

        return await sdk.Auth.GetStepUpRequirementsAsync(cancellationToken) switch
        {
            AccountStepUpRequirements required when Missing(required, input.StepUp) is { } message => Invalid(AccountRoutes.DeleteSection, message),
            AccountStepUpRequirements => await sdk.Auth.DeleteMeAsync(StepUp(input.StepUp), cancellationToken) switch
            {
                AccountDeletedResponse => new AccountRedirected("/", SignOut: true),
                ApiFailure failure => Refused(AccountRoutes.DeleteSection, failure),
            },
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> ExportAsync(
        TerraScaleClient sdk,
        StepUpInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        return await sdk.Auth.GetStepUpRequirementsAsync(cancellationToken) switch
        {
            AccountStepUpRequirements required when Missing(required, input) is { } message => Invalid(AccountRoutes.ExportSection, message),
            AccountStepUpRequirements => await sdk.Auth.ExportAccountDataAsync(StepUp(input), cancellationToken) switch
            {
                AccountDataExport document => new AccountDownloadReady(JsonSerializer.Serialize(document, WorkspaceJson.Pretty), AccountRoutes.ExportFileName),
                ApiFailure failure => Refused(AccountRoutes.ExportSection, failure),
            },
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static async ValueTask<AccountCommandOutcome> RequestEmailChangeAsync(
        TerraScaleClient sdk,
        RequestEmailChangeInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var newEmail = input.NewEmail.Trim();
        if (newEmail.Length == 0 || !newEmail.Contains('@', StringComparison.Ordinal))
        {
            return Invalid(AccountRoutes.EmailChangeSection, "Enter a valid new email address.");
        }

        return await sdk.Auth.GetStepUpRequirementsAsync(cancellationToken) switch
        {
            AccountStepUpRequirements required when Missing(required, input.StepUp) is { } message => Invalid(AccountRoutes.EmailChangeSection, message),
            AccountStepUpRequirements => await sdk.Auth.RequestEmailChangeAsync(newEmail, StepUp(input.StepUp), cancellationToken) switch
            {
                EmailChangePendingResponse pending => new AccountMutated(
                    "Confirmation code sent",
                    $"We sent a 6-digit code to {pending.NewEmail}. Enter it below within 10 minutes to finish changing your email.",
                    AccountRoutes.EmailChangeFormId,
                    OpenEmailChangeConfirm: true),
                ApiFailure failure => Refused(AccountRoutes.EmailChangeSection, failure),
            },
            ApiFailure failure => new AccountApiFailed(failure),
        };
    }

    public static string DownloadScript(AccountDownloadReady download) =>
        $"(() => {{ const link = document.createElement('a'); link.href = URL.createObjectURL(new Blob([{DashboardJson.JsString(download.Json)}], {{ type: 'application/json' }})); link.download = {DashboardJson.JsString(download.FileName)}; document.body.append(link); link.click(); link.remove(); setTimeout(() => URL.revokeObjectURL(link.href), 60000); }})();";

    private static string? Missing(AccountStepUpRequirements required, StepUpInput input) =>
        required.SignInRequired ? "Sign in again first. This needs a sign-in from the last 10 minutes."
        : required.PasswordRequired && input.Password.Length == 0 ? "Enter your current password."
        : required.CodeRequired && input.Code.Trim().Length == 0 ? "Enter an authenticator code or a recovery code."
        : null;

    private static AccountStepUp StepUp(StepUpInput input)
    {
        var normalizedCode = string.Concat(input.Code.Where(static c => !char.IsWhiteSpace(c)));
        return new(input.Password.Length == 0 ? null : input.Password, normalizedCode.Length > 0 ? normalizedCode : null);
    }

    private static AccountStepUpRefused Invalid(string section, string message) =>
        new(section, new DashboardError("Check the details", message, StatusCodes.Status400BadRequest, DashboardTones.Warn, "validation_error"));

    private static AccountStepUpRefused Refused(string section, ApiFailure failure) =>
        new(section, DashboardErrorMapper.Map(failure));
}
