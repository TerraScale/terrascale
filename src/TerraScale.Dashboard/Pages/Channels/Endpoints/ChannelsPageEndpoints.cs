using TerraScale.Dashboard.Pages.Channels.Models;
using TerraScale.Dashboard.Pages.Channels.ViewModels;
using TerraScale.Dashboard.Pages.Channels.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Channels.Endpoints;

internal static class ChannelsRenderer
{
    public static async ValueTask RenderAsync(
        ChannelsViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var db = view["db"].Trim();
        var range = view["range"].Trim();
        var model = await viewModel.LoadAsync(scope, db.Length > 0 ? db : null, range.Length > 0 ? range : null, cancellationToken);
        await scope.PatchTabAsync<ChannelsTab>(
            writer,
            DashboardResponses.Parameters((nameof(ChannelsTab.Model), (object?)model)),
            cancellationToken);
    }
}

public sealed class ChannelsStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ChannelsViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>, IWorkspaceFrame
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    ValueTask IWorkspaceFrame.RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ChannelsRenderer.RenderAsync(viewModel, writer, scope, view, cancellationToken);

    public override void Configure()
    {
        Get(ChannelsRoutes.StreamPath);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var view = WorkspaceView.FromRequest(HttpContext, ChannelsRoutes.Key);
        return scopes.RespondStreamAsync(
            HttpContext,
            ChannelsRoutes.Key,
            scope => ValueTask.FromResult(live.Periodic(
                RefreshInterval,
                (writer, _, ct) => ChannelsRenderer.RenderAsync(viewModel, writer, scope, view, ct))),
            cancellationToken);
    }
}
