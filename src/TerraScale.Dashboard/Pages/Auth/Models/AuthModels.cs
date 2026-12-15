using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.Models;

public sealed record LoginPageModel(
    DashboardOptions Options,
    string Next,
    string? Email = null,
    DashboardError? Error = null,
    bool SessionEnded = false);

public sealed record RegisterPageModel(
    DashboardOptions Options,
    string Next,
    string? Name = null,
    string? Email = null,
    DashboardError? Error = null);

public sealed record ForgotPasswordPageModel(
    string Next,
    string? Email = null,
    string? Sent = null,
    DashboardError? Error = null);

public sealed record ResetPasswordPageModel(
    string? Token,
    string Next,
    bool Done = false,
    DashboardError? Error = null);

public sealed record VerifyEmailPageModel(
    string? Token,
    bool Done = false,
    DashboardError? Error = null);

public sealed record MfaChallengePageModel(
    string Next,
    DashboardError? Error = null);

public sealed record LoginCodePageModel(
    string Next,
    string? Email = null,
    string? Sent = null,
    bool ShowCodeForm = false,
    DashboardError? Error = null,
    int AgeSeconds = 0);

public sealed record MagicLinkPageModel(
    string Next,
    string? Email = null,
    string? Token = null,
    string? Sent = null,
    DashboardError? Error = null);

public sealed record ConsentPageModel(DashboardUser User, OAuthConsentView View)
{
    private static readonly Dictionary<string, string> ScopeDescriptions = new(StringComparer.Ordinal)
    {
        ["openid"] = "Confirm your TerraScale identity",
        ["profile"] = "Read your name",
        ["email"] = "Read your email address and whether it is verified",
        ["offline_access"] = "Stay signed in when you are not using the app",
    };

    public string? RedirectHost =>
        Uri.TryCreate(View.RedirectUri, UriKind.Absolute, out var uri) && uri.Authority.Length > 0 ? uri.GetLeftPart(UriPartial.Authority) : null;

    public static string DescribeScope(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ScopeDescriptions.TryGetValue(scope, out var description) ? description : "Access granted for this permission";
    }
}

public readonly record struct AuthSignedIn(string Token, string Next);

public readonly record struct AuthMfaRequired(string ChallengeToken, string Next);

public readonly record struct AuthFailed(DashboardError Error);

public readonly union LoginSubmitOutcome(AuthSignedIn, AuthMfaRequired, AuthFailed);

public readonly union RegisterSubmitOutcome(AuthSignedIn, AuthFailed);

public readonly record struct MfaChallengeExpired(DashboardError Error);

public readonly union MfaSubmitOutcome(AuthSignedIn, MfaChallengeExpired, AuthFailed);

public readonly record struct ForgotPasswordSent(string Message);

public readonly union ForgotPasswordFlowOutcome(ForgotPasswordSent, AuthFailed);

public readonly record struct PasswordlessRequestSent(string Message);

public readonly union PasswordlessRequestOutcome(PasswordlessRequestSent, AuthFailed);

public readonly record struct PasswordResetDone;

public readonly record struct PasswordResetMissingToken;

public readonly union ResetPasswordFlowOutcome(PasswordResetDone, PasswordResetMissingToken, AuthFailed);

public readonly record struct EmailVerifiedDone;

public readonly record struct EmailVerifyMissingToken;

public readonly union VerifyEmailFlowOutcome(EmailVerifiedDone, EmailVerifyMissingToken, AuthFailed);

public readonly record struct ConsentPrompt(ConsentPageModel Model);

public readonly record struct ConsentFailed(string Message, int StatusCode);

public readonly union ConsentLookupOutcome(ConsentPrompt, ConsentFailed);
