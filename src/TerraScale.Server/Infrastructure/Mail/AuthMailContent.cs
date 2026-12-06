using System.Globalization;
using TerraScale.Dashboard.Components;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed class AuthMailContent(ServerConfig config, IServiceProvider services, ILoggerFactory loggerFactory)
{
    public const string VerifyEmailPath = "/verify-email";
    public const string ResetPasswordPath = "/reset-password";
    public const string BillingPath = "/app/billing";

    private readonly RazorFragmentRenderer _renderer = new(services, loggerFactory);

    public ValueTask<OutgoingMail> VerificationAsync(string to, string name, string token, CancellationToken cancellationToken) =>
        ComposeAsync(
            to,
            "Verify your TerraScale email address",
            name,
            "Confirm this email address to finish setting up your TerraScale account and to link Google or GitHub sign-in.",
            "Verify email address",
            Link(VerifyEmailPath, token),
            "This link expires in 24 hours. If you did not create a TerraScale account, you can ignore this email.",
            cancellationToken);

    public ValueTask<OutgoingMail> PasswordResetAsync(string to, string name, string token, CancellationToken cancellationToken) =>
        ComposeAsync(
            to,
            "Reset your TerraScale password",
            name,
            "We received a request to reset the password for your TerraScale account. Choose a new password with the button below.",
            "Reset password",
            Link(ResetPasswordPath, token),
            "This link expires in 1 hour and can be used once. Resetting your password signs out every session. If you did not ask for a reset, you can ignore this email.",
            cancellationToken);

    public ValueTask<OutgoingMail> ProjectInviteAsync(
        string to,
        string projectName,
        string inviterEmail,
        string role,
        string acceptUrl,
        CancellationToken cancellationToken) =>
        ComposeAsync(
            to,
            $"You were invited to {projectName} on TerraScale",
            to,
            $"{inviterEmail} invited you to join project '{projectName}' as {role}. Sign in with this email address and accept the invitation below.",
            "Accept project invitation",
            acceptUrl,
            "This invitation expires in 7 days and can only be accepted by the invited email address. If you were not expecting this invitation, you can ignore this email.",
            cancellationToken);

    public ValueTask<OutgoingMail> PlanActivatedAsync(string to, string name, string planName, CancellationToken cancellationToken) =>
        ComposeAsync(
            to,
            $"Your TerraScale {planName} plan is active",
            name,
            $"Thanks for upgrading. Your account is now on the {planName} plan and its higher limits apply to every project you own right away.",
            "View billing",
            BillingUrl,
            "Receipts and invoices are emailed by Stripe. You can change or cancel your plan at any time from the billing page.",
            cancellationToken);

    public ValueTask<OutgoingMail> PaymentFailedAsync(string to, string name, string planName, CancellationToken cancellationToken) =>
        ComposeAsync(
            to,
            "Action required: your TerraScale payment failed",
            name,
            $"We could not collect the latest payment for your {planName} plan. Update your payment method to keep your projects running without interruption.",
            "Update payment method",
            BillingUrl,
            "Stripe retries the charge automatically. If payment keeps failing, the subscription is canceled and your account returns to the Free plan limits.",
            cancellationToken);

    public ValueTask<OutgoingMail> CancellationScheduledAsync(
        string to,
        string name,
        string planName,
        DateTimeOffset? periodEnd,
        CancellationToken cancellationToken) =>
        ComposeAsync(
            to,
            $"Your TerraScale {planName} plan is set to cancel",
            name,
            periodEnd is { } end
                ? $"Your {planName} plan will stay active until {end.UtcDateTime.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)} and then return to the Free plan."
                : $"Your {planName} plan will stay active until the end of the current billing period and then return to the Free plan.",
            "Keep my plan",
            BillingUrl,
            "Changed your mind? Resume the subscription from the billing page before the period ends.",
            cancellationToken);

    public ValueTask<OutgoingMail> SubscriptionEndedAsync(string to, string name, string planName, CancellationToken cancellationToken) =>
        ComposeAsync(
            to,
            "Your TerraScale subscription has ended",
            name,
            $"Your {planName} subscription has ended and your account is back on the Free plan. Projects above the Free plan limits keep their data but cannot grow until you upgrade again.",
            "Choose a plan",
            BillingUrl,
            "If this was unexpected, check your payment method in the billing portal or reply to your last Stripe receipt.",
            cancellationToken);

    private string BillingUrl => $"{config.PublicUrl.TrimEnd('/')}{BillingPath}";

    private string Link(string path, string token) => $"{config.PublicUrl}{path}?token={Uri.EscapeDataString(token)}";

    private async ValueTask<OutgoingMail> ComposeAsync(
        string to,
        string subject,
        string name,
        string intro,
        string actionLabel,
        string actionUrl,
        string footnote,
        CancellationToken cancellationToken)
    {
        var greeting = name.Trim() is { Length: > 0 } trimmed ? trimmed : to;
        var html = await _renderer.RenderAsync<AuthMailBody>(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AuthMailBody.Heading)] = subject,
                [nameof(AuthMailBody.Name)] = greeting,
                [nameof(AuthMailBody.Intro)] = intro,
                [nameof(AuthMailBody.ActionLabel)] = actionLabel,
                [nameof(AuthMailBody.ActionUrl)] = actionUrl,
                [nameof(AuthMailBody.Footnote)] = footnote,
            },
            cancellationToken);
        string[] lines =
        [
            $"Hi {greeting},",
            string.Empty,
            intro,
            string.Empty,
            $"{actionLabel}: {actionUrl}",
            string.Empty,
            footnote,
            string.Empty,
            "TerraScale",
        ];
        return new OutgoingMail(to, subject, string.Join("\r\n", lines), html);
    }
}
