using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class AuthPreviewEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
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
            DashboardUser user when Console => await AuthorizePlatformOwnerAsync(user, cancellationToken),
            DashboardUser => Render(),
            DashboardAnonymous => Results.StatusCode(StatusCodes.Status401Unauthorized),
            DashboardUnavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> AuthorizePlatformOwnerAsync(DashboardUser user, CancellationToken cancellationToken)
    {
        var client = sdk.ForToken(HttpContext, user.Token);
        return await client.Projects.GetProjectAsync(sdk.Options.PlatformProjectId, cancellationToken) switch
        {
            ProjectInfo { IsPlatform: true, Role: ProjectRoles.Owner } project when project.OwnerId == user.Id => Render(),
            ProjectInfo => Results.StatusCode(StatusCodes.Status403Forbidden),
            ApiFailure failure when failure is TerraScale.Sdk.NotFound or Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            ApiFailure => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        };
    }

    private bool Console => DashboardUrls.Query(HttpContext, AuthTabModel.PreviewConsoleQuery) == "1";

    private string AppName()
    {
        if (Console)
        {
            return "TerraScale";
        }

        var name = DashboardUrls.Query(HttpContext, AuthTabModel.PreviewAppNameQuery).Trim();
        return name.Length is > 0 and <= AuthBranding.MaxBrandName && !name.Any(char.IsControl) ? name : "Your app";
    }

    private AuthMethods Methods()
    {
        var keys = DashboardUrls.Query(HttpContext, AuthTabModel.PreviewMethodsQuery)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return AuthMethods.FromKeys(keys);
    }

    private RazorComponentResult<HostedAuthPage> Render()
    {
        var branding = AuthTabViewModel.BrandingFrom(HttpContext.Request.Query);
        return RazorResults.Page<HostedAuthPage>(DashboardResponses.Parameters(
            (nameof(HostedAuthPage.AppName), AppName()),
            (nameof(HostedAuthPage.Mode), HostedAuthPage.LoginMode),
            (nameof(HostedAuthPage.Branding), branding),
            (nameof(HostedAuthPage.Methods), Methods()),
            (nameof(HostedAuthPage.Routes), HostedAuthRoutes.Preview),
            (nameof(HostedAuthPage.Hosted), !Console),
            (nameof(HostedAuthPage.Preview), true)));
    }
}
