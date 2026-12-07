using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Pages.Shell.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Shell.Endpoints;

public sealed class AppShellEndpoint(DashboardSession session, DashboardSdkFactory sdk, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/{tab?}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var tabKey = DashboardUrls.Route(HttpContext, "tab");
        var tab = tabKey.Length == 0 ? DashboardTabs.Default : DashboardTabs.Find(tabKey);
        if (tab is null)
        {
            return Results.Redirect(DashboardUrls.AppHome);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await RenderAsync(user, tab, cancellationToken),
            DashboardAnonymous => RenderMessage(ShellViewModel.SignInMessage(tab, DashboardUrls.CurrentPathAndQuery(HttpContext))),
            DashboardUnavailable unavailable => RenderMessage(ShellViewModel.UnavailableMessage(unavailable, tab), StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> RenderAsync(DashboardUser user, DashboardTab tab, CancellationToken cancellationToken)
    {
        var state = await ShellViewModel.LoadAsync(
            sdk.ForToken(HttpContext, user.Token),
            DashboardUrls.Query(HttpContext, DashboardTabScopes.ProjectQuery),
            DashboardCookies.Read(HttpContext, DashboardCookies.Project),
            cancellationToken);
        ShellRequest.RememberProject(HttpContext, state.ActiveProject);
        return RazorResults.Page<AppShell>(DashboardResponses.Parameters(
            (nameof(AppShell.User), user),
            (nameof(AppShell.Options), options),
            (nameof(AppShell.Tab), tab),
            (nameof(AppShell.Projects), state.Projects),
            (nameof(AppShell.ActiveProjectId), state.ActiveProject?.Id),
            (nameof(AppShell.ProjectsError), state.ProjectsError),
            (nameof(AppShell.Summary), state.Summary),
            (nameof(AppShell.StreamUrl), DashboardTabs.StreamUrl(tab.Key, state.ActiveProject?.Id, HttpContext.Request.Query))));
    }

    private static RazorComponentResult<ShellMessagePage> RenderMessage(ShellMessageModel model, int statusCode = StatusCodes.Status200OK) =>
        RazorResults.Page<ShellMessagePage>(
            DashboardResponses.Parameters((nameof(ShellMessagePage.Model), model)),
            statusCode);
}
