using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Pages.Team.ViewModels;
using TerraScale.Dashboard.Pages.Team.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Team.Endpoints;

internal static class TeamRenderer
{
    public static async ValueTask RenderAsync(
        TeamViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await viewModel.LoadAsync(scope.Client, projectId, scope.User.Id, TeamRoutes.ActionOf(view), TeamRoutes.CursorOf(view), trigger, cancellationToken);
        var section = view["section"] switch
        {
            "invites" => "invites",
            "audit" => "audit",
            _ => model.ActionFilter.Length > 0 || !model.IsFirstAuditPage ? "audit" : "team",
        };
        await scope.PatchTabAsync<TeamTab>(
            writer,
            DashboardResponses.Parameters(
                (nameof(TeamTab.Model), model),
                (nameof(TeamTab.Section), section)),
            cancellationToken);
    }
}

public sealed class TeamTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TeamViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => TeamRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        TeamRenderer.RenderAsync(viewModel, writer, scope, view, null, cancellationToken);
}

public sealed class TeamStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TeamViewModel viewModel) : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => TeamRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => TeamRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        TeamRenderer.RenderAsync(viewModel, writer, scope, view, trigger, cancellationToken);
}
