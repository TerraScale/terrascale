using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Pages.Overview.Models;
using TerraScale.Dashboard.Pages.Overview.ViewModels;
using TerraScale.Dashboard.Pages.Overview.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Overview.Endpoints;

public sealed class OverviewTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => OverviewRoutes.Key;

    protected override async ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await PatchNoProjectAsync(writer, cancellationToken);
            return;
        }

        if (scope.InitialProject is { } active && string.Equals(active.Id, projectId, StringComparison.Ordinal))
        {
            await PatchOverviewAsync(writer, scope.Client, active, options.HostingEnabled, cancellationToken);
            return;
        }

        var requested = view[DashboardTabScopes.ProjectQuery].Length > 0;
        await (await scope.Client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => PatchOverviewAsync(writer, scope.Client, project, options.HostingEnabled, cancellationToken),
            ApiFailure failure when !requested && failure is NotFound or Forbidden => PatchNoProjectAsync(writer, cancellationToken),
            ApiFailure failure => DashboardResponses.TabFailedAsync(
                writer, DashboardErrorMapper.Map(failure), DashboardTabs.PageUrl(TabKey, projectId), false, cancellationToken),
        });
    }

    private static async ValueTask PatchOverviewAsync(
        DatastarWriter writer,
        TerraScaleClient client,
        ProjectInfo project,
        bool hostingEnabled,
        CancellationToken cancellationToken)
    {
        var model = await OverviewViewModel.LoadAsync(client, project, hostingEnabled, cancellationToken);
        await DashboardResponses.PatchTabAsync<OverviewTab>(writer, DashboardResponses.Parameters((nameof(OverviewTab.Model), model)), cancellationToken);
    }

    private static ValueTask PatchNoProjectAsync(DatastarWriter writer, CancellationToken cancellationToken) =>
        DashboardResponses.PatchTabAsync<FirstProjectCard>(writer, DashboardResponses.Parameters(), cancellationToken);
}
