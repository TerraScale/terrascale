using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class OAuthConsentPageEndpoint(DashboardSession session, IOAuthConsentBridge bridge) : EndpointWithoutRequest<IResult>
{
    public static IResult InvalidRequest(string message) => AuthRenderer.ConsentError(message, StatusCodes.Status400BadRequest);

    public override void Configure()
    {
        Get("/oauth/consent");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        DashboardResponses.ApplyFrameProtection(HttpContext);
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await RenderAsync(user, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardUrls.CurrentPathAndQuery(HttpContext))),
            DashboardUnavailable unavailable => AuthRenderer.ConsentError(
                DashboardErrorMapper.Map(unavailable.Failure).Message,
                StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> RenderAsync(DashboardUser user, CancellationToken cancellationToken)
    {
        var requestToken = DashboardUrls.Query(HttpContext, "request");
        return await AuthViewModel.LookupConsentAsync(bridge, user, requestToken, cancellationToken) switch
        {
            ConsentPrompt prompt => AuthRenderer.Consent(prompt.Model),
            ConsentFailed failed => AuthRenderer.ConsentError(failed.Message, failed.StatusCode),
        };
    }
}
