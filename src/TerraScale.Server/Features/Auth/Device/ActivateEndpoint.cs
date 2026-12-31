using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using TerraScale.Dashboard.Pages.Activate;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth.Device;

public sealed class ActivateEndpoint(DeviceService devices, OAuthConsentTokens consent, LocalRateLimiter limiter, AuditStore audit)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Verbs(HttpMethods.Get, HttpMethods.Post);
        Route("/activate");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        OAuthFrameProtection.Apply(HttpContext);
        HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        HttpContext.Response.Headers["X-Robots-Tag"] = "noindex";
        var address = LocalRateLimiter.ClientKey(HttpContext.Connection.RemoteIpAddress);
        if (limiter.Acquire("device-view:" + address, 20) is RateLimitExceeded)
        {
            return Message("Too many requests. Try again in a minute.", 429);
        }
        var post = HttpMethods.IsPost(HttpContext.Request.Method);
        var form = post ? await DashboardForm.ReadAsync(HttpContext, cancellationToken) : null;
        var code = post ? form?["code"] : AuthHttp.QueryValue(HttpContext, "code");
        if (code is null || !DeviceService.ValidCode(code)) { return Expired(); }
        if (HttpContext.RequestServices.GetService<DashboardSession>() is not { } session)
        {
            return Message("Open the link on the console.", 503);
        }
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor($"/activate?code={code}")),
            DashboardUnavailable => Message("Sign-in is unavailable. Try again shortly.", 503),
            DashboardUser account when !ActivationAccount.IsVerified(account) => Message("Verify your email, then reopen the link in your terminal.", 403),
            DashboardUser user => await ProcessAsync(user, code, form, cancellationToken),
        };
    }

    private async ValueTask<IResult> ProcessAsync(DashboardUser user, string code, DashboardForm? form, CancellationToken ct)
    {
        var action = form is null ? "view" : form["decision"];
        var binding = "device|" + code;
        if (form is not null && (action is not ("approve" or "deny") || !consent.VerifyCsrf(binding, user.Token, form["csrf_token"])))
        {
            return Message("Reopen the link in your terminal and try again.", 403);
        }
        var reply = await devices.SendAsync(new DeviceCall(code[..6], code, action, user.Id), ct);
        if (reply.Status == "unavailable") { return Message("Try again shortly.", 503); }
        if (reply.Status != action) { return Expired(); }
        if (form is null)
        {
            return RazorResults.Page<ActivatePage>(DashboardResponses.Parameters(
                (nameof(ActivatePage.DeviceName), reply.Name),
                (nameof(ActivatePage.Country), reply.Country),
                (nameof(ActivatePage.Email), user.Email),
                (nameof(ActivatePage.Code), code),
                (nameof(ActivatePage.Csrf), consent.CsrfToken(binding, user.Token))));
        }
        var approved = action == "approve";
        await audit.RecordAsync(HttpContext, PlatformIdentity.ProjectId, approved ? "auth.device.approved" : "auth.device.denied", "user", user.Id);
        return Message(approved ? "Approved. Return to your terminal." : "Sign-in denied. You can close this tab.", 200);
    }

    private static RazorComponentResult<ActivatePage> Expired() => Message("This link is no longer valid. Start sign-in again in your terminal.", 400);

    private static RazorComponentResult<ActivatePage> Message(string message, int status) =>
        RazorResults.Page<ActivatePage>(DashboardResponses.Parameters((nameof(ActivatePage.Message), message)), status);
}
