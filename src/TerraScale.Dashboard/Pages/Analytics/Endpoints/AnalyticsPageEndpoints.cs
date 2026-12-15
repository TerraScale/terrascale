using TerraScale.Dashboard.Pages.Analytics.Models;
using TerraScale.Dashboard.Pages.Analytics.ViewModels;
using TerraScale.Dashboard.Pages.Analytics.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Analytics.Endpoints;

internal static class AnalyticsRenderer
{
    public static DatastarResponse Fragment(AnalyticsViewModel viewModel, DashboardTabScope scope, WorkspaceView view) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, view, null, null, cancellationToken));

    public static async ValueTask RenderAsync(
        AnalyticsViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        AnalyticsDatabaseList? known,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await viewModel.LoadAsync(scope.Client, projectId, view, trigger, known, cancellationToken);
        await DashboardResponses.PatchTabAsync<AnalyticsTab>(writer, DashboardResponses.Parameters((nameof(AnalyticsTab.Model), model)), cancellationToken);
    }
}

public sealed class AnalyticsTabEndpoint(DashboardTabScopes scopes, AnalyticsViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/metrics");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            AnalyticsRoutes.Key,
            scope => ValueTask.FromResult(AnalyticsRenderer.Fragment(viewModel, scope, WorkspaceView.FromRequest(HttpContext, AnalyticsRoutes.Key))),
            cancellationToken);
}

public sealed class AnalyticsStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, AnalyticsViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AnalyticsRenderer.RenderAsync(viewModel, writer, scope, view, null, null, cancellationToken);

    public override void Configure()
    {
        Get("/app/_/stream/metrics");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, AnalyticsRoutes.Key, scope =>
        {
            var view = WorkspaceView.FromRequest(HttpContext, AnalyticsRoutes.Key);
            var known = new AnalyticsDatabaseList();
            return ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => AnalyticsRenderer.RenderAsync(viewModel, writer, scope, view, trigger, known, ct),
                AnalyticsRoutes.Relevant,
                DashboardUrls.Query(HttpContext, DashboardLiveFeed.RenderedQuery)));
        }, cancellationToken);
}
