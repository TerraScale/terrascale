using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class AuthPreviewEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AuthTabModel.PreviewRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var headers = HttpContext.Response.Headers;
        headers.CacheControl = "no-store";
        headers.XFrameOptions = "SAMEORIGIN";
        headers.ContentSecurityPolicy = "frame-ancestors 'self'; form-action 'none'; base-uri 'none'";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        headers["Referrer-Policy"] = "no-referrer";
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => Render(),
            DashboardAnonymous => Results.StatusCode(StatusCodes.Status401Unauthorized),
            DashboardUnavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        };
    }

    private string AppName()
    {
        var name = DashboardUrls.Query(HttpContext, AuthTabModel.PreviewAppNameQuery).Trim();
        return name.Length is > 0 and <= AuthBranding.MaxBrandName && !name.Any(char.IsControl) ? name : "Your app";
    }

    private RazorComponentResult<AppAccount> Render()
    {
        var branding = AuthTabViewModel.BrandingFrom(HttpContext.Request.Query);
        return RazorResults.Page<AppAccount>(DashboardResponses.Parameters(
            (nameof(AppAccount.AppName), AppName()),
            (nameof(AppAccount.PageUrl), "/"),
            (nameof(AppAccount.Mode), "login"),
            (nameof(AppAccount.Branding), branding),
            (nameof(AppAccount.Preview), true)));
    }
}
