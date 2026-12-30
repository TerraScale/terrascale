namespace TerraScale.Server.Infrastructure.Mail;

public sealed class AuthMailContent(ServerConfig config, IMailRenderer renderer)
{
    public const string VerifyEmailPath = "/verify-email";
    public const string ResetPasswordPath = "/reset-password";
    public const string MagicLinkPath = "/login/magic";
    public const string BillingPath = "/app/billing";
    public const string EndsKeysMark = "&keys=1";

    public ValueTask<OutgoingMail> VerificationAsync(string to, string name, string token, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new VerifyEmailMail(to, name, Link(VerifyEmailPath, token)), cancellationToken);

    public ValueTask<OutgoingMail> PasswordResetAsync(string to, string name, string token, Guid? flow, bool endsKeys, CancellationToken cancellationToken)
    {
        var url = Link(ResetPasswordPath, token) + (endsKeys ? EndsKeysMark : string.Empty);
        return renderer.RenderAsync(new PasswordResetMail(to, name, flow is { } id ? $"{url}&flow={id:N}" : url), cancellationToken);
    }

    public ValueTask<OutgoingMail> SignInCodeAsync(string to, string name, string code, bool endsKeys, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new SignInCodeMail(to, name, code) { EndsKeys = endsKeys }, cancellationToken);

    public ValueTask<OutgoingMail> MagicLinkAsync(string to, string name, string token, Guid? flow, bool endsKeys, CancellationToken cancellationToken)
    {
        var url = Link(MagicLinkPath, token) + (endsKeys ? EndsKeysMark : string.Empty);
        return renderer.RenderAsync(new MagicLinkMail(to, name, flow is { } id ? $"{url}&flow={id:N}" : url), cancellationToken);
    }

    public ValueTask<OutgoingMail> EmailChangeCodeAsync(string to, string name, string newEmail, string code, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new EmailChangeCodeMail(to, name, newEmail, code), cancellationToken);

    public ValueTask<OutgoingMail> EmailChangeNoticeAsync(string to, string name, string newEmail, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new EmailChangeNoticeMail(to, name, newEmail), cancellationToken);

    public ValueTask<OutgoingMail> ProjectInviteAsync(
        string to,
        string projectName,
        string inviterEmail,
        string role,
        string acceptUrl,
        CancellationToken cancellationToken) =>
        renderer.RenderAsync(new ProjectInviteMail(to, projectName, inviterEmail, role, acceptUrl), cancellationToken);

    public ValueTask<OutgoingMail> PlanActivatedAsync(string to, string name, string planName, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new PlanActivatedMail(to, name, planName, BillingUrl), cancellationToken);

    public ValueTask<OutgoingMail> RequestThresholdAsync(
        UserInfo user, Features.Billing.UsageNotice notice, CancellationToken cancellationToken) =>
        renderer.RenderAsync(
            new RequestThresholdMail(user.Email, user.Name, notice.Plan.Name, notice.Period, notice.Percent, notice.Used, notice.Limit, BillingUrl)
            {
                ProjectId = notice.ProjectId,
                ProjectName = notice.ProjectName,
                PlatformOwned = notice.PlatformOwned,
                Storage = notice.Storage,
                PlanSlug = notice.Plan.Slug,
            },
            cancellationToken);

    public ValueTask<OutgoingMail> PaymentFailedAsync(string to, string name, string planName, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new PaymentFailedMail(to, name, planName, BillingUrl), cancellationToken);

    public ValueTask<OutgoingMail> CancellationScheduledAsync(
        string to,
        string name,
        string planName,
        DateTimeOffset? periodEnd,
        CancellationToken cancellationToken) =>
        renderer.RenderAsync(new CancellationScheduledMail(to, name, planName, periodEnd, BillingUrl), cancellationToken);

    public ValueTask<OutgoingMail> SubscriptionEndedAsync(string to, string name, string planName, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new SubscriptionEndedMail(to, name, planName, BillingUrl), cancellationToken);

    private string BillingUrl => $"{config.PublicUrl.TrimEnd('/')}{BillingPath}";

    private string Link(string path, string token) => $"{config.PublicUrl.TrimEnd('/')}{path}?token={Uri.EscapeDataString(token)}";
}
