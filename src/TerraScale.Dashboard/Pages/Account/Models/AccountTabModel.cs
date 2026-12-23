using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Account.Models;

public sealed record EmailVerificationBannerModel(DashboardUser User, string? ProjectId)
{
    public bool Show => !User.Info.EmailVerified;

    public string Email => User.Email;

    public string ResendUrl => AccountRoutes.ActionUrl(AccountRoutes.ResendVerificationAction, ProjectId);

    public string Busy => AccountRoutes.Busy(User.Id, "verification-resend");
}

public sealed record MfaPanelModel(string UserId, string? ProjectId, MfaStatus? Status)
{
    public string SetupUrl => AccountRoutes.ActionUrl(AccountRoutes.MfaSetupAction, ProjectId);

    public string DisableUrl => AccountRoutes.ActionUrl(AccountRoutes.MfaDisableAction, ProjectId);

    public string RegenerateUrl => AccountRoutes.ActionUrl(AccountRoutes.MfaRegenerateAction, ProjectId);

    public string SetupBusy => AccountRoutes.Busy(UserId, "mfa-setup");

    public string DisableBusy => AccountRoutes.Busy(UserId, "mfa-disable");

    public string RegenerateBusy => AccountRoutes.Busy(UserId, "mfa-regenerate");

    public static string RecoveryText(int remaining) => remaining == 1 ? "1 recovery code left" : $"{remaining} recovery codes left";
}

public sealed record MfaRecoveryModalModel(IReadOnlyList<string> RecoveryCodes);

public sealed record PasskeysPanelModel(string UserId, string? ProjectId, IReadOnlyList<PasskeyInfo>? Passkeys, AccountStepUpModel StepUp)
{
    public string RenameUrl => AccountRoutes.ActionUrl(AccountRoutes.PasskeyRenameAction, ProjectId);

    public string DeleteUrl => AccountRoutes.ActionUrl(AccountRoutes.PasskeyDeleteAction, ProjectId);

    public string RenameBusy(string id) => AccountRoutes.Busy(UserId, "passkey-rename", id);

    public string DeleteBusy(string id) => AccountRoutes.Busy(UserId, "passkey-delete", id);
}

public sealed record MfaSetupModalModel(MfaSetup Setup, string ConfirmUrl, string Busy)
{
    public QrCode? Qr { get; } = QrCode.Encode(Setup.OtpauthUri) switch
    {
        QrCode code => code,
        QrTooLong => null,
    };

    public string SecretGroups => string.Join(' ', Setup.Secret.Chunk(4).Select(static group => new string(group)));
}

public sealed record ConnectedAccountsPanelModel(string UserId, string? ProjectId, SocialIdentityList? Social)
{
    public string UnlinkUrl => AccountRoutes.ActionUrl(AccountRoutes.SocialUnlinkAction, ProjectId);

    public string UnlinkBusy(string provider) => AccountRoutes.Busy(UserId, "social-unlink", provider);

    public string LinkUrl(string provider) => AccountRoutes.SocialStart(provider, AccountRoutes.PageUrl(ProjectId));

    public static IEnumerable<string> Providers(SocialIdentityList social)
    {
        ArgumentNullException.ThrowIfNull(social);
        return social.AvailableProviders
            .Concat(social.Items.Select(static item => item.Provider))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    public static string Label(string provider) =>
        provider == SocialProviders.Google ? "Google"
        : provider == SocialProviders.GitHub ? "GitHub"
        : provider;
}

public sealed record AccountStepUpModel(
    string Section,
    AccountStepUpRequirements? Requirements,
    IReadOnlyList<string> SignInProviders,
    string ReturnUrl,
    DashboardError? Error)
{
    public bool AskPassword => Requirements is not { PasswordRequired: false };

    public bool PasswordRequired => Requirements is { PasswordRequired: true };

    public bool AskCode => Requirements is not { CodeRequired: false };

    public bool CodeRequired => Requirements is { CodeRequired: true };

    public bool SignInRequired => Requirements is { SignInRequired: true };

    public DateTimeOffset? RecentUntil => Requirements is { PasswordRequired: false, SignInRequired: false, RecentSignInUntil: { } until } ? until : null;

    public string FieldId(string name) => $"account-{Section}-{name}";

    public string SignInUrl(string provider) => AccountRoutes.SocialStart(provider, ReturnUrl);
}

public sealed record AccountTabModel(
    DashboardUser User,
    string? ProjectId,
    IReadOnlyList<AccountSession> Sessions,
    EmailVerificationBannerModel Verification,
    MfaPanelModel Mfa,
    PasskeysPanelModel Passkeys,
    ConnectedAccountsPanelModel Social,
    AccountStepUpModel EmailChangeStepUp,
    AccountStepUpModel DeleteStepUp,
    AccountStepUpModel ExportStepUp,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    bool EmailChangePending = false)
{
    public bool? HasPassword => EmailChangeStepUp.Requirements is { PasswordRequired: true }
        ? true
        : EmailChangeStepUp.Requirements is { PasswordRequired: false } ? false : null;

    public bool Passwordless => HasPassword is false;

    public bool? PasswordRequired => HasPassword;

    public string ExportUrl => AccountRoutes.ActionUrl(AccountRoutes.ExportAction, ProjectId);

    public string EmailChangeUrl => AccountRoutes.ActionUrl(AccountRoutes.EmailChangeAction, ProjectId);

    public string EmailChangeConfirmUrl => AccountRoutes.ActionUrl(AccountRoutes.EmailChangeConfirmAction, ProjectId);

    public bool EmailChangeBlocked => EmailChangeStepUp.SignInRequired;

    public bool DeleteBlocked => DeleteStepUp.SignInRequired;

    public bool ExportBlocked => ExportStepUp.SignInRequired;

    public string ProfileUrl => AccountRoutes.ActionUrl(AccountRoutes.ProfileAction, ProjectId);

    public string PasswordUrl => AccountRoutes.ActionUrl(AccountRoutes.PasswordAction, ProjectId);

    public string RevokeOtherSessionsUrl => AccountRoutes.ActionUrl(AccountRoutes.RevokeOtherSessionsAction, ProjectId);

    public string LogoutAllUrl => AccountRoutes.ActionUrl(AccountRoutes.LogoutAllAction, ProjectId);

    public string RevokeSessionUrl => AccountRoutes.ActionUrl(AccountRoutes.RevokeSessionAction, ProjectId);

    public string DeleteUrl => AccountRoutes.ActionUrl(AccountRoutes.DeleteAction, ProjectId);

    public static string ClientLabel(AccountSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return (session.Browser, session.System) switch
        {
            (null, _) => "Unknown browser",
            (SignInClient.Other, null or SignInClient.Other) => "Other browser",
            (SignInClient.Other, { } system) => $"Other browser on {system}",
            ({ } browser, null or SignInClient.Other) => browser,
            ({ } browser, { } system) => $"{browser} on {system}",
        };
    }

    public int OtherSessions => Sessions.Count(static session => !session.Current);

    public string DeleteGuard =>
        $"(${AccountRoutes.DeleteConfirmSignal} || '').trim().toLowerCase() !== {DashboardJson.JsString(User.Email.Trim().ToLowerInvariant())}";

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        AccountRoutes.Busy(User.Id, action, keys);

    public string Since(DateTimeOffset at) => $"{Span(RenderedAt - at)} ago";

    public string Until(DateTimeOffset at) => at > RenderedAt ? $"in {Span(at - RenderedAt)}" : "expired";

    private static string Span(TimeSpan span) =>
        span.TotalMinutes < 1 ? "under a minute"
        : span.TotalHours < 1 ? Plural((int)span.TotalMinutes, "minute")
        : span.TotalDays < 1 ? Plural((int)span.TotalHours, "hour")
        : Plural((int)span.TotalDays, "day");

    private static string Plural(int count, string unit) =>
        count == 1 ? $"1 {unit}" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{count} {unit}s");
}
