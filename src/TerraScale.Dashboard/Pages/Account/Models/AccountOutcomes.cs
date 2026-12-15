namespace TerraScale.Dashboard.Pages.Account.Models;

public sealed record UpdateProfileInput(string Name);

public sealed record ChangePasswordInput(string CurrentPassword, string NewPassword, string ConfirmPassword);

public sealed record DeleteAccountInput(string Confirmation, string AccountEmail, StepUpInput StepUp);

public sealed record StepUpInput(string Password, string Code);

public sealed record DisableMfaInput(string Password, string Code);

public sealed record RequestEmailChangeInput(string NewEmail, StepUpInput StepUp);

public sealed record RenamePasskeyInput(string PasskeyId, string Name);

public readonly record struct AccountMutated(string Title, string Message, string? ResetFormId = null, bool CloseMfaSetup = false, bool OpenEmailChangeConfirm = false);

public readonly record struct AccountIdentityUpdated(UserInfo Info, string Title, string Message, string? ResetFormId = null);

public readonly record struct AccountRedirected(string Destination, bool SignOut = false);

public readonly record struct AccountMfaSetupOpened(MfaSetupModalModel Modal);

public readonly record struct AccountMfaRecoveryOpened(MfaRecoveryModalModel Modal);

public readonly record struct AccountValidationFailed(string Message);

public readonly record struct AccountApiFailed(ApiFailure Failure, bool RefreshTab = true);

public readonly record struct AccountRevokePartlyFailed(ApiFailure Failure, int Revoked, int Total);

public readonly record struct AccountStepUpRefused(string Section, DashboardError Error);

public readonly record struct AccountDownloadReady(string Json, string FileName);

public readonly union AccountCommandOutcome(
    AccountMutated,
    AccountIdentityUpdated,
    AccountRedirected,
    AccountMfaSetupOpened,
    AccountMfaRecoveryOpened,
    AccountValidationFailed,
    AccountApiFailed,
    AccountRevokePartlyFailed,
    AccountStepUpRefused,
    AccountDownloadReady);
