using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Auth;

public static class AuthPages
{
    public static IResult Login(DashboardOptions options, string next, string? email = null, DashboardError? error = null) =>
        NoStore(RazorResults.Page<LoginPage>(
            DashboardResponses.Parameters(
                (nameof(LoginPage.Options), options),
                (nameof(LoginPage.Next), next),
                (nameof(LoginPage.Email), email),
                (nameof(LoginPage.Error), error)),
            error?.StatusCode ?? StatusCodes.Status200OK));

    public static IResult Register(DashboardOptions options, string next, string? name = null, string? email = null, DashboardError? error = null) =>
        NoStore(RazorResults.Page<RegisterPage>(
            DashboardResponses.Parameters(
                (nameof(RegisterPage.Options), options),
                (nameof(RegisterPage.Next), next),
                (nameof(RegisterPage.Name), name),
                (nameof(RegisterPage.Email), email),
                (nameof(RegisterPage.Error), error)),
            error?.StatusCode ?? StatusCodes.Status200OK));

    public static IResult ForgotPassword(string? email = null, string? sent = null, DashboardError? error = null) =>
        NoStore(RazorResults.Page<ForgotPasswordPage>(
            DashboardResponses.Parameters(
                (nameof(ForgotPasswordPage.Email), email),
                (nameof(ForgotPasswordPage.Sent), sent),
                (nameof(ForgotPasswordPage.Error), error)),
            error?.StatusCode ?? StatusCodes.Status200OK));

    public static IResult ResetPassword(string? token, bool done = false, DashboardError? error = null) =>
        NoStore(RazorResults.Page<ResetPasswordPage>(
            DashboardResponses.Parameters(
                (nameof(ResetPasswordPage.Token), token),
                (nameof(ResetPasswordPage.Done), done),
                (nameof(ResetPasswordPage.Error), error)),
            error?.StatusCode ?? StatusCodes.Status200OK));

    public static IResult VerifyEmail(string? token, bool done = false, DashboardError? error = null) =>
        NoStore(RazorResults.Page<VerifyEmailPage>(
            DashboardResponses.Parameters(
                (nameof(VerifyEmailPage.Token), token),
                (nameof(VerifyEmailPage.Done), done),
                (nameof(VerifyEmailPage.Error), error)),
            error?.StatusCode ?? StatusCodes.Status200OK));

    public static IResult MfaChallenge(string next, DashboardError? error = null) =>
        NoStore(RazorResults.Page<MfaChallengePage>(
            DashboardResponses.Parameters(
                (nameof(MfaChallengePage.Next), next),
                (nameof(MfaChallengePage.Error), error)),
            error?.StatusCode ?? StatusCodes.Status200OK));

    public static DashboardError Missing(string message) =>
        new("Check the details", message, StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError, null);

    public static string NextFrom(HttpContext context, DashboardForm? form = null)
    {
        var fromForm = form?["next"];
        return DashboardUrls.SafeNext(fromForm is { Length: > 0 } ? fromForm : DashboardUrls.Query(context, "next"));
    }

    public static IResult SeeOther(string location) => new SeeOtherResult(location);

    private static NoStoreResult NoStore(IResult inner) => new NoStoreResult(inner);

    private sealed class NoStoreResult(IResult inner) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            httpContext.Response.Headers.CacheControl = "no-store";
            return inner.ExecuteAsync(httpContext);
        }
    }

    private sealed class SeeOtherResult(string location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            httpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
            httpContext.Response.Headers.Location = location;
            httpContext.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        }
    }
}
