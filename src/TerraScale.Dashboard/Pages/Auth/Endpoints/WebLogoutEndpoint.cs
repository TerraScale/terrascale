using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class WebLogoutEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.Logout);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (DashboardSdkFactory.SessionToken(HttpContext) is { } token)
        {
            var revoked = await AuthViewModel.LogoutAsync(sdk.ForToken(HttpContext, token), cancellationToken);
            HttpContext.Response.Headers["X-TerraScale-Session-Revoked"] = revoked ? "true" : "false";
        }

        var form = HttpContext.Request.HasFormContentType ? await DashboardForm.ReadAsync(HttpContext, cancellationToken) : null;
        var next = form is null ? DashboardUrls.AppHome : DashboardUrls.SafeNext(form["next"]);
        DashboardSession.SignOut(HttpContext);
        return AuthRenderer.SeeOther(DashboardUrls.WithNext(DashboardUrls.Login, next));
    }
}
