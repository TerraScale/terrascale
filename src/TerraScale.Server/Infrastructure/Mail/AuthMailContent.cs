using TerraScale.Dashboard.Components;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed class AuthMailContent(ServerConfig config, IServiceProvider services, ILoggerFactory loggerFactory)
{
    public const string VerifyEmailPath = "/verify-email";
    public const string ResetPasswordPath = "/reset-password";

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
