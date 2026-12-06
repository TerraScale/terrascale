using System.Globalization;
using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Shell;

public sealed class AppNavigationEndpoint(DashboardSession session, DashboardSdkFactory sdk, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(DashboardTabs.NavigateRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var target = ShellProjects.Parse(DashboardUrls.Query(HttpContext, DashboardTabs.NavigateQuery));
        if (target.Tab is not { } tab)
        {
            return DatastarResults.Redirect(DashboardUrls.AppHome);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await NavigateAsync(user, tab, target, cancellationToken),
            DashboardAnonymous => DashboardResponses.SignInRedirect(target.Path),
            DashboardUnavailable unavailable => DashboardResponses.Unavailable(unavailable),
        };
    }

    private async ValueTask<DatastarResponse> NavigateAsync(DashboardUser user, DashboardTab tab, ShellTarget target, CancellationToken cancellationToken)
    {
        var client = sdk.ForToken(HttpContext, user.Token);
        var listedTask = client.Projects.ListAsync(cancellationToken);
        var summaryTask = client.Auth.GetSummaryAsync(cancellationToken);
        await Task.WhenAll(listedTask, summaryTask);
        var (projects, error) = ShellProjects.Of(await listedTask);
        var summary = ShellProjects.SummaryOf(await summaryTask);
        var active = ShellProjects.Select(projects, target.ProjectId, DashboardCookies.Read(HttpContext, DashboardCookies.Project));
        ShellProjects.Remember(HttpContext, active);
        var needsProject = tab.ProjectScoped && active is null;
        var nonce = timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var streamUrl = needsProject
            ? null
            : DashboardUrls.Append(DashboardTabs.StreamUrl(tab.Key, active?.Id, target.Query), DashboardTabs.NavigationQuery, nonce);
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [DashboardTabs.TabSignal] = tab.Key,
            [DashboardTabs.ProjectSignal] = active?.Id ?? string.Empty,
            [DashboardTabs.NavSignal] = false,
            [DashboardTabs.LiveSignal] = false,
        };
        if (needsProject)
        {
            signals[DashboardTabs.LoadingSignal] = false;
        }

        var main = DashboardResponses.Parameters(
            (nameof(WorkspaceMain.Tab), tab),
            (nameof(WorkspaceMain.Projects), projects),
            (nameof(WorkspaceMain.ActiveProjectId), active?.Id),
            (nameof(WorkspaceMain.ProjectsError), error),
            (nameof(WorkspaceMain.Summary), summary),
            (nameof(WorkspaceMain.StreamUrl), streamUrl));
        var title = DashboardJson.JsString(DashboardTabs.Title(tab));
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: ct);
            await writer.PatchComponentAsync<WorkspaceMain>(main, DashboardTabs.MainSelector, DatastarPatchMode.Outer, ct);
            if (needsProject)
            {
                await DashboardResponses.PatchTabAsync<NoProjectState>(writer, null, ct);
            }

            await writer.ExecuteScriptAsync($"document.title = {title};", autoRemove: true, ct);
        });
    }
}
