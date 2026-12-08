namespace TerraScale.Dashboard.Pages.Account.Models;

public sealed record UpdateProfileInput(string Name);

public sealed record ChangePasswordInput(string CurrentPassword, string NewPassword, string ConfirmPassword);

public sealed record DeleteAccountInput(string Confirmation, string AccountEmail);

public sealed record DisableMfaInput(string Password, string Code);

public readonly record struct AccountMutated(string Title, string Message, string? ResetFormId = null, bool CloseMfaSetup = false);

public readonly record struct AccountRedirected(string Destination, bool SignOut = false);

public readonly record struct AccountMfaSetupOpened(MfaSetupModalModel Modal);

public readonly record struct AccountValidationFailed(string Message);

public readonly record struct AccountApiFailed(ApiFailure Failure, bool RefreshTab = true);

public readonly record struct AccountRevokePartlyFailed(ApiFailure Failure, int Revoked, int Total);

public readonly union AccountCommandOutcome(
    AccountMutated,
    AccountRedirected,
    AccountMfaSetupOpened,
    AccountValidationFailed,
    AccountApiFailed,
    AccountRevokePartlyFailed);

public readonly record struct AccountExportReady(AccountDataExport Document, string FileName);

public readonly record struct AccountExportFailed(ApiFailure Failure);

public readonly union AccountExportOutcome(AccountExportReady, AccountExportFailed);
