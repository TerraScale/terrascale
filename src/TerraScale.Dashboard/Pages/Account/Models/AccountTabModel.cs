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

    public string SetupBusy => AccountRoutes.Busy(UserId, "mfa-setup");

    public string DisableBusy => AccountRoutes.Busy(UserId, "mfa-disable");

    public static string RecoveryText(int remaining) => remaining == 1 ? "1 recovery code left" : $"{remaining} recovery codes left";
}

public sealed record MfaSetupModalModel(MfaSetup Setup, string ConfirmUrl, string Busy)
{
    public QrCode? Qr { get; } = QrCode.Encode(Setup.OtpauthUri) switch
    {
        QrCode code => code,
        QrTooLong => null,
    };

    public string SecretGroups => string.Join(' ', Setup.Secret.Chunk(4).Select(static group => new string(group)));

    public string SecretCopyExpression => DashboardResponses.CopyString(DashboardJson.JsString(Setup.Secret));

    public string LinkCopyExpression => DashboardResponses.CopyString(DashboardJson.JsString(Setup.OtpauthUri));

    public string RecoveryCopyExpression =>
        DashboardResponses.CopyString(DashboardJson.JsString(string.Join('\n', Setup.RecoveryCodes)), "Copy codes");
}

public sealed record ConnectedAccountsPanelModel(string UserId, string? ProjectId, SocialIdentityList? Social)
{
    public string UnlinkUrl => AccountRoutes.ActionUrl(AccountRoutes.SocialUnlinkAction, ProjectId);

    public string UnlinkBusy(string provider) => AccountRoutes.Busy(UserId, "social-unlink", provider);

    public static string LinkUrl(string provider) =>
        DashboardUrls.SocialStart(provider, DashboardTabs.PageUrl(AccountRoutes.Key, null));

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

public sealed record AccountTabModel(
    DashboardUser User,
    string? ProjectId,
    IReadOnlyList<AccountSession> Sessions,
    EmailVerificationBannerModel Verification,
    MfaPanelModel Mfa,
    ConnectedAccountsPanelModel Social,
    DashboardError? Error,
    DateTimeOffset RenderedAt)
{
    public string ProfileUrl => AccountRoutes.ActionUrl(AccountRoutes.ProfileAction, ProjectId);

    public string PasswordUrl => AccountRoutes.ActionUrl(AccountRoutes.PasswordAction, ProjectId);

    public string RevokeOtherSessionsUrl => AccountRoutes.ActionUrl(AccountRoutes.RevokeOtherSessionsAction, ProjectId);

    public string LogoutAllUrl => AccountRoutes.ActionUrl(AccountRoutes.LogoutAllAction, ProjectId);

    public string RevokeSessionUrl => AccountRoutes.ActionUrl(AccountRoutes.RevokeSessionAction, ProjectId);

    public string DeleteUrl => AccountRoutes.ActionUrl(AccountRoutes.DeleteAction, ProjectId);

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

    public static string ShortSessionId(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return id.Length > 14 ? $"{id[..14]}…" : id;
    }
}
