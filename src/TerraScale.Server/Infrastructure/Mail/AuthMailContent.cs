namespace TerraScale.Server.Infrastructure.Mail;

public sealed class AuthMailContent(ServerConfig config, IMailRenderer renderer)
{
    public const string VerifyEmailPath = "/verify-email";
    public const string ResetPasswordPath = "/reset-password";
    public const string BillingPath = "/app/billing";

    public ValueTask<OutgoingMail> VerificationAsync(string to, string name, string token, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new VerifyEmailMail(to, name, Link(VerifyEmailPath, token)), cancellationToken);

    public ValueTask<OutgoingMail> PasswordResetAsync(string to, string name, string token, CancellationToken cancellationToken) =>
        renderer.RenderAsync(new PasswordResetMail(to, name, Link(ResetPasswordPath, token)), cancellationToken);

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
