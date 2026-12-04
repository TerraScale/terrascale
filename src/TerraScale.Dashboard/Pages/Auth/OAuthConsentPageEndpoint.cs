using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Auth;

public sealed class OAuthConsentPageEndpoint(DashboardSession session, IOAuthConsentBridge bridge) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/oauth/consent");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        ApplyFrameProtection(HttpContext);
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await RenderAsync(user, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardUrls.CurrentPathAndQuery(HttpContext))),
            DashboardUnavailable unavailable => Error(DashboardErrorMapper.Map(unavailable.Failure).Message, StatusCodes.Status503ServiceUnavailable),
        };
    }

    public static void ApplyFrameProtection(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    }

    private async ValueTask<IResult> RenderAsync(DashboardUser user, CancellationToken cancellationToken)
    {
        var requestToken = DashboardUrls.Query(HttpContext, "request");
        if (requestToken.Length == 0)
        {
            return Error("The authorization request is missing. Return to the application and start sign-in again.", StatusCodes.Status400BadRequest);
        }

        var lookup = await bridge.LookupAsync(user.Id, user.Token, requestToken, cancellationToken);
        return lookup switch
        {
            OAuthConsentView view => RazorResults.Page<ConsentPage>(DashboardResponses.Parameters(
                (nameof(ConsentPage.User), user),
                (nameof(ConsentPage.View), view))),
            OAuthConsentRejected rejected => Error(rejected.Message, StatusCodes.Status400BadRequest),
        };
    }

    private static RazorComponentResult<ConsentErrorPage> Error(string message, int statusCode) =>
        RazorResults.Page<ConsentErrorPage>(DashboardResponses.Parameters((nameof(ConsentErrorPage.Message), message)), statusCode);
}
