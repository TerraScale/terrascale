using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.Models;

public static class AccountRoutes
{
    public const string Key = "account";
    public const string ProfileAction = "profile";
    public const string PasswordAction = "password";
    public const string ResendVerificationAction = "verification/resend";
    public const string RevokeSessionAction = "sessions/revoke";
    public const string RevokeOtherSessionsAction = "sessions/revoke-others";
    public const string LogoutAllAction = "sessions/logout-all";
    public const string DeleteAction = "delete";
    public const string ExportAction = "export";
    public const string MfaSetupAction = "mfa/setup";
    public const string MfaConfirmAction = "mfa/confirm";
    public const string MfaDisableAction = "mfa/disable";
    public const string SocialUnlinkAction = "social/unlink";
    public const string DeleteConfirmSignal = "_deleteConfirm";
    public const string PasswordFormId = "account-password-form";
    public const string MfaSetupModalId = "ts-mfa-setup";
    public const string MfaConfirmFormId = "account-mfa-confirm-form";
    public const string MfaDisableFormId = "account-mfa-disable-form";
    public const string ExportFileName = "terrascale-account-export.json";
    public const int MaxNameLength = 100;

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "sessions", "users", "user_mfa", "social_accounts" };

    public static string ExportUrl { get; } = DashboardTabs.ActionUrl(Key, ExportAction, null);

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
            && live.Collection is { } collection
            && Collections.Contains(collection);
    }

    public static string PageUrl(string? projectId) => DashboardTabs.PageUrl(Key, projectId);

    public static string ActionUrl(string action, string? projectId) => DashboardTabs.ActionUrl(Key, action, projectId);

    public static string Busy(string userId, string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([Key, userId, action, .. keys]);
}
