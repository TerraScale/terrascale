using TerraScale.Dashboard.Pages.Files.Models;
using TerraScale.Dashboard.Pages.Files.ViewModels;
using TerraScale.Dashboard.Pages.Files.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Files.Endpoints;

internal static class FilesRenderer
{
    public static async ValueTask<FilesTabModel> RenderModelAsync(
        FilesViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        string requestedBucket,
        string prefix,
        string cursor,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(
            scope.Client,
            scope.RequireProjectId,
            trigger is null ? scope.InitialProject : null,
            requestedBucket,
            prefix,
            cursor,
            trigger,
            actionError,
            cancellationToken);
        await scope.PatchTabAsync<FilesTab>(
            writer,
            DashboardResponses.Parameters((nameof(FilesTab.Model), model)),
            cancellationToken);
        return model;
    }

    public static async ValueTask RenderAsync(
        FilesViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        string requestedBucket,
        string prefix,
        string cursor,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken) =>
        await RenderModelAsync(viewModel, writer, scope, requestedBucket, prefix, cursor, trigger, actionError, cancellationToken);

    public static WorkspaceRender For(FilesViewModel viewModel, DashboardTabScope scope, string bucket, string prefix, string cursor) =>
        (writer, error, cancellationToken) => RenderAsync(viewModel, writer, scope, bucket, prefix, cursor, null, error, cancellationToken);
}

public sealed class FilesTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, FilesViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => FilesRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        FilesRenderer.RenderAsync(viewModel, writer, scope, view[FilesRoutes.BucketField], FilesRoutes.PrefixOf(view), FilesRoutes.CursorOf(view), null, null, cancellationToken);
}

public sealed class FilesStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, FilesViewModel viewModel)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => FilesRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => FilesRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        FilesRenderer.RenderAsync(viewModel, writer, scope, view[FilesRoutes.BucketField], FilesRoutes.PrefixOf(view), FilesRoutes.CursorOf(view), trigger, null, cancellationToken);
}
