using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

internal static class ExplorerRenderer
{
    public static async ValueTask RenderAsync(
        ExplorerViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        ExplorerState state,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope, state, trigger, actionError, cancellationToken);
        await PatchAsync(writer, model, cancellationToken);
    }

    public static ValueTask PatchAsync(DatastarWriter writer, ExplorerModel model, CancellationToken cancellationToken) =>
        DashboardResponses.PatchTabAsync<ExplorerTab>(
            writer,
            DashboardResponses.Parameters((nameof(ExplorerTab.Model), model)),
            cancellationToken);

    public static ValueTask PatchVersionAsync(
        DatastarWriter writer,
        string collection,
        StoredDocument document,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(document);
        return writer.PatchComponentAsync<ExplorerVersionField>(
            DashboardResponses.Parameters(
                (nameof(ExplorerVersionField.Collection), collection),
                (nameof(ExplorerVersionField.DocumentId), document.Id),
                (nameof(ExplorerVersionField.UpdatedAt), document.UpdatedAt)),
            $"#{ExplorerVersion.FieldId(collection, document.Id)}",
            DatastarPatchMode.Replace,
            cancellationToken);
    }

    public static WorkspaceRender For(ExplorerViewModel viewModel, DashboardTabScope scope, ExplorerState state) =>
        (writer, error, cancellationToken) => RenderAsync(viewModel, writer, scope, state, null, error, cancellationToken);
}

public sealed class ExplorerTabEndpoint(DashboardTabScopes scopes, ExplorerViewModel viewModel) : WorkspaceTabEndpoint(scopes)
{
    protected override string TabKey => ExplorerRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ExplorerRenderer.RenderAsync(viewModel, writer, scope, ExplorerState.From(view), null, null, cancellationToken);
}

public sealed class ExplorerStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ExplorerViewModel viewModel)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => ExplorerRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) =>
        ExplorerRoutes.AcceptsStreamEvent(live, ExplorerState.From(view));

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        ExplorerRenderer.RenderAsync(viewModel, writer, scope, ExplorerState.From(view), trigger, null, cancellationToken);
}
