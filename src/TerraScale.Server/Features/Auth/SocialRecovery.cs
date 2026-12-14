using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Pages.Shell.Views;
using TerraScale.Endpoints.Razor;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

internal static class SocialRecovery
{
    internal static bool WantsHtml(HttpContext context) =>
        context.Request.GetTypedHeaders().Accept?.Any(static type =>
            type.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && type.Quality is null or > 0) == true;

    internal static IResult Render(HttpContext context, IResult result, string? returnUrl = null)
    {
        if (result is not ApiErrorResult error || !WantsHtml(context))
        {
            return result;
        }

        var (title, message) = error.Code switch
        {
            "social_denied" => ("Sign-in canceled", "You can try again or choose a different sign-in method."),
            "invalid_state" or "invalid_request" or "invalid_return_url" => ("Start again", "This sign-in link is incomplete or expired. Start a new sign-in in this browser."),
            "email_unverified" => ("Verify your email", "Verify the email address with your sign-in provider before trying again."),
            "social_email_conflict" => ("Verify your TerraScale email", "Sign in with your password and verify your email before linking the provider in Account settings."),
            "account_changed" or "unauthorized" => ("Check your account", "Sign in to the intended account and try linking the provider again from Account settings."),
            "provider_not_supported" or "provider_not_configured" or "feature_disabled" => ("Sign-in method unavailable", "Choose another sign-in method, such as an email code."),
            _ => ("Sign-in interrupted", "Try again in a moment or choose another sign-in method."),
        };
        var next = DashboardUrls.SafeNext(returnUrl);
        var model = new ShellMessageModel(
            "Sign-in didn’t finish",
            new DashboardError(title, message, error.StatusCode, DashboardTones.Warn, error.Code),
            DashboardUrls.LoginFor(next),
            next.StartsWith("/app/account", StringComparison.Ordinal) ? "Return to account settings" : "Try signing in again");
        return RazorResults.Page<ShellMessagePage>(
            DashboardResponses.Parameters((nameof(ShellMessagePage.Model), model)),
            error.StatusCode);
    }
}
