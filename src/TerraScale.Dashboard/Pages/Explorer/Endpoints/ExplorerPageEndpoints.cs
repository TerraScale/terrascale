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

    public static ValueTask PatchEditorAsync(
        DatastarWriter writer,
        string projectId,
        ExplorerState state,
        ExplorerEditorState editor,
        bool pendingOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(editor);
        return writer.PatchComponentAsync<ExplorerDocumentEditor>(
            DashboardResponses.Parameters(
                (nameof(ExplorerDocumentEditor.ProjectId), projectId),
                (nameof(ExplorerDocumentEditor.State), state),
                (nameof(ExplorerDocumentEditor.Editor), editor)),
            $"#{state.EditorId(projectId, editor.Document.Id)}{(pendingOnly ? "[data-editor-pending]" : string.Empty)}",
            DatastarPatchMode.Replace,
            cancellationToken);
    }

    public static ValueTask PatchRowAsync(DatastarWriter writer, string projectId, ExplorerState state, StoredDocument document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(document);
        return writer.PatchComponentAsync<LiveRowView>(
            DashboardResponses.Parameters(
                (nameof(LiveRowView.Document), document),
                (nameof(LiveRowView.ProjectId), projectId),
                (nameof(LiveRowView.State), state),
                (nameof(LiveRowView.Flash), "a")),
            $"#{ExplorerRoutes.RowId(document.Id)}[data-target='{state.TargetKey(projectId)}'] > #{ExplorerRoutes.RowViewId(document.Id)}",
            DatastarPatchMode.Replace,
            cancellationToken);
    }

    public static ValueTask PatchInsertBodyAsync(DatastarWriter writer, string projectId, ExplorerState state, CollectionDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(state);
        return writer.PatchComponentAsync<ExplorerInsertBody>(
            DashboardResponses.Parameters(
                (nameof(ExplorerInsertBody.ProjectId), projectId),
                (nameof(ExplorerInsertBody.State), state),
                (nameof(ExplorerInsertBody.Definition), definition)),
            $"#{state.InsertBodyId(projectId)}",
            DatastarPatchMode.Replace,
            cancellationToken);
    }

    public static WorkspaceRender For(ExplorerViewModel viewModel, DashboardTabScope scope, ExplorerState state) =>
        (writer, error, cancellationToken) => RenderAsync(viewModel, writer, scope, state, null, error, cancellationToken);
}

public sealed class ExplorerTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ExplorerViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => ExplorerRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ExplorerRenderer.RenderAsync(viewModel, writer, scope, ExplorerState.From(view), null, null, cancellationToken);
}

public sealed class ExplorerStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ExplorerViewModel viewModel)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => ExplorerRoutes.Key;

    protected override bool FollowsDocuments(WorkspaceView view) => ExplorerRoutes.FollowsDocuments(ExplorerState.From(view));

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
