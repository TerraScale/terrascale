using TerraScale.Dashboard.Pages.Audit.Models;
using TerraScale.Dashboard.Pages.Audit.ViewModels;
using TerraScale.Dashboard.Pages.Audit.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Audit.Endpoints;

internal static class AuditRenderer
{
    public static async ValueTask RenderAsync(
        AuditViewModel viewModel,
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

        var model = await viewModel.LoadAsync(
            scope,
            projectId,
            AuditRoutes.ActionOf(view),
            AuditRoutes.CategoryOf(view),
            AuditRoutes.CursorOf(view),
            trigger,
            cancellationToken);
        await scope.PatchTabAsync<AuditTab>(
            writer,
            DashboardResponses.Parameters((nameof(AuditTab.Model), model)),
            cancellationToken);
    }
}

public sealed class AuditTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, AuditViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AuditRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AuditRenderer.RenderAsync(viewModel, writer, scope, view, null, cancellationToken);
}

public sealed class AuditStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, AuditViewModel viewModel) : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => AuditRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => AuditRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        AuditRenderer.RenderAsync(viewModel, writer, scope, view, trigger, cancellationToken);
}
