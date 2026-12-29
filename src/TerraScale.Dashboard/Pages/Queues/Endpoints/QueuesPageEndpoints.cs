using TerraScale.Dashboard.Pages.Queues.Models;
using TerraScale.Dashboard.Pages.Queues.ViewModels;
using TerraScale.Dashboard.Pages.Queues.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Queues.Endpoints;

internal static class QueuesRenderer
{
    public static async ValueTask RenderAsync(
        DashboardTabScopes scopes,
        QueuesViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        QueuesQuery query,
        bool pushUrl,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope, scopes, query, cancellationToken);
        await scope.PatchTabAsync<QueuesTab>(
            writer,
            DashboardResponses.Parameters((nameof(QueuesTab.Model), model)),
            cancellationToken);
        if (pushUrl)
        {
            await writer.ExecuteScriptAsync(query.PushScript(scope.RequireProjectId), autoRemove: true, cancellationToken);
        }
    }
}

public sealed class QueuesTabEndpoint : WorkspaceTabEndpoint
{
    private readonly DashboardTabScopes _scopes;
    private readonly QueuesViewModel _viewModel;

    public QueuesTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, QueuesViewModel viewModel) : base(scopes, live)
    {
        _scopes = scopes;
        _viewModel = viewModel;
    }

    protected override string TabKey => QueuesRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesRenderer.RenderAsync(_scopes, _viewModel, writer, scope, QueuesQuery.From(view), pushUrl: false, cancellationToken);
}

public sealed class QueuesStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, QueuesViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        QueuesRenderer.RenderAsync(scopes, viewModel, writer, scope, QueuesQuery.From(view), pushUrl: false, cancellationToken);

    public override void Configure()
    {
        Get(QueuesRoutes.StreamPath);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var view = WorkspaceView.FromRequest(HttpContext, QueuesRoutes.Key);
        return scopes.RespondStreamAsync(
            HttpContext,
            QueuesRoutes.Key,
            scope => ValueTask.FromResult(live.Periodic(
                RefreshInterval,
                (writer, _, ct) => QueuesRenderer.RenderAsync(scopes, viewModel, writer, scope, QueuesQuery.From(view), pushUrl: false, ct))),
            cancellationToken);
    }
}
