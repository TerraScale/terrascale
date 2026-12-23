using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

internal static class AuthRenderer
{
    public static IResult Login(LoginPageModel model) =>
        NoStore(RazorResults.Page<LoginPage>(
            DashboardResponses.Parameters((nameof(LoginPage.Model), model)),
            StatusOf(model.Error, model.Fields)));

    public static IResult Register(RegisterPageModel model) =>
        NoStore(RazorResults.Page<RegisterPage>(
            DashboardResponses.Parameters((nameof(RegisterPage.Model), model)),
            StatusOf(model.Error, model.Fields)));

    public static IResult ForgotPassword(ForgotPasswordPageModel model) =>
        NoStore(RazorResults.Page<ForgotPasswordPage>(
            DashboardResponses.Parameters((nameof(ForgotPasswordPage.Model), model)),
            StatusOf(model.Error, model.Fields)));

    public static IResult ResetPassword(ResetPasswordPageModel model) =>
        NoStore(RazorResults.Page<ResetPasswordPage>(
            DashboardResponses.Parameters((nameof(ResetPasswordPage.Model), model)),
            StatusOf(model.Error, model.Fields)));

    public static IResult VerifyEmail(VerifyEmailPageModel model) =>
        NoStore(RazorResults.Page<VerifyEmailPage>(
            DashboardResponses.Parameters((nameof(VerifyEmailPage.Model), model)),
            model.Error?.StatusCode ?? StatusCodes.Status200OK));

    public static IResult MfaChallenge(MfaChallengePageModel model) =>
        NoStore(RazorResults.Page<MfaChallengePage>(
            DashboardResponses.Parameters((nameof(MfaChallengePage.Model), model)),
            StatusOf(model.Error, model.Fields)));

    public static IResult LoginCode(LoginCodePageModel model) =>
        NoStore(RazorResults.Page<LoginCodePage>(
            DashboardResponses.Parameters((nameof(LoginCodePage.Model), model)),
            StatusOf(model.Error, model.Fields)));

    public static IResult MagicLink(MagicLinkPageModel model) =>
        NoStore(RazorResults.Page<MagicLinkPage>(
            DashboardResponses.Parameters((nameof(MagicLinkPage.Model), model)),
            StatusOf(model.Error, model.Fields)));

    public static RazorComponentResult<ConsentPage> Consent(ConsentPageModel model) =>
        RazorResults.Page<ConsentPage>(DashboardResponses.Parameters((nameof(ConsentPage.Model), model)));

    public static RazorComponentResult<ConsentErrorPage> ConsentError(string message, int statusCode) =>
        RazorResults.Page<ConsentErrorPage>(DashboardResponses.Parameters((nameof(ConsentErrorPage.Message), message), (nameof(ConsentErrorPage.Unavailable), statusCode >= 500)), statusCode);

    public static IResult SeeOther(string location) => new SeeOtherResult(location);

    private static int StatusOf(DashboardError? error, AuthFieldErrors? fields) =>
        error?.StatusCode ?? (fields is { Any: true } ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);

    private static NoStoreResult NoStore(IResult inner) => new(inner);

    private sealed class NoStoreResult(IResult inner) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            httpContext.Response.Headers.CacheControl = "no-store";
            if (httpContext.Request.QueryString.HasValue)
            {
                httpContext.Response.Headers["Referrer-Policy"] = "strict-origin";
            }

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
