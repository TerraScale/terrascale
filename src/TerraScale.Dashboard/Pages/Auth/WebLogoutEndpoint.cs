using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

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
            var outcome = await sdk.ForToken(HttpContext, token).Auth.LogoutAsync(cancellationToken);
            var revoked = outcome switch
            {
                LogoutResponse response => response.SignedOut,
                ApiFailure => false,
            };
            HttpContext.Response.Headers["X-TerraScale-Session-Revoked"] = revoked ? "true" : "false";
        }

        DashboardSession.SignOut(HttpContext);
        return AuthPages.SeeOther(DashboardUrls.Login);
    }
}
