using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.Models;

public static class AccountRoutes
{
    public const string Key = "account";
    public const string ProfileAction = "profile";
    public const string PasswordAction = "password";
    public const string EmailChangeAction = "email/change";
    public const string EmailChangeConfirmAction = "email/confirm";
    public const string ResendVerificationAction = "verification/resend";
    public const string RevokeSessionAction = "sessions/revoke";
    public const string RevokeOtherSessionsAction = "sessions/revoke-others";
    public const string LogoutAllAction = "sessions/logout-all";
    public const string DeleteAction = "delete";
    public const string ExportAction = "export";
    public const string MfaSetupAction = "mfa/setup";
    public const string MfaConfirmAction = "mfa/confirm";
    public const string MfaDisableAction = "mfa/disable";
    public const string MfaRegenerateAction = "mfa/recovery-codes";
    public const string PasskeyRenameAction = "passkeys/rename";
    public const string PasskeyDeleteAction = "passkeys/delete";
    public const string SocialUnlinkAction = "social/unlink";
    public const string DeleteConfirmSignal = "_deleteConfirm";
    public const string DeleteSection = "delete";
    public const string ExportSection = "export";
    public const string EmailChangeSection = "email";
    public const string DeleteFormId = "account-delete-form";
    public const string ExportFormId = "account-export-form";
    public const string PasswordFormId = "account-password-form";
    public const string EmailChangeFormId = "account-email-change-form";
    public const string EmailChangeConfirmFormId = "account-email-confirm-form";
    public const string MfaSetupModalId = "ts-mfa-setup";
    public const string MfaRecoveryModalId = "ts-mfa-recovery-modal";
    public const string MfaConfirmFormId = "account-mfa-confirm-form";
    public const string MfaDisableFormId = "account-mfa-disable-form";
    public const string MfaRegenerateFormId = "account-mfa-regenerate-form";
    public const string ExportFileName = "terrascale-account-export.json";
    public const int MaxNameLength = 120;

    public static string SocialStart(string provider, string returnUrl) =>
        DashboardUrls.Append(DashboardUrls.SocialStart(provider, returnUrl), "currentAccount", "true");

    public static string PageUrl(string? projectId) => DashboardTabs.PageUrl(Key, projectId);

    public static string ActionUrl(string action, string? projectId) => DashboardTabs.ActionUrl(Key, action, projectId);

    public static string Busy(string userId, string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([Key, userId, action, .. keys]);
}
