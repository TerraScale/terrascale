using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerQueryEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ExplorerViewModel viewModel) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ExplorerRoutes.Key;

    protected override string ActionPath => "query";

    protected override ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return ValueTask.FromResult(NeedProject());
        }

        var state = ExplorerState.From(view) with { Offset = 0 };
        if (state.InputError is { } invalid)
        {
            return ValueTask.FromResult(WorkspaceResponses.Invalid(invalid));
        }

        return ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
        {
            var rendered = live.RenderMark();
            var model = await viewModel.LoadAsync(scope, state, null, null, ct);
            await ExplorerRenderer.PatchAsync(writer, model, ct);
            await DashboardResponses.RepointStreamAsync(writer, DashboardLiveFeed.WithRenderMark(model.State.StreamUrl(projectId), rendered), ct);
            await DashboardResponses.ReplaceUrlAsync(writer, model.State.PageUrl(projectId), ct);
            await DashboardResponses.TabLoadedAsync(writer, ct);
        }));
    }
}

public abstract class ExplorerDocumentEndpoint(DashboardTabScopes scopes, ExplorerViewModel viewModel) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ExplorerRoutes.Key;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var state = ExplorerState.From(view);
        if (!ExplorerRoutes.IsTarget(state))
        {
            return WorkspaceResponses.Invalid("Choose a valid database and collection in the Explorer first.");
        }

        var outcome = await ExecuteCommandAsync(scope.Client, projectId, state, form, cancellationToken);
        var streamOwnsRows = string.Equals(form[ExplorerRoutes.LiveField], "1", StringComparison.Ordinal);
        return Respond(outcome, projectId, state, ExplorerRenderer.For(viewModel, scope, state), streamOwnsRows);
    }

    protected abstract ValueTask<ExplorerCommandOutcome> ExecuteCommandAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        DashboardForm form,
        CancellationToken cancellationToken);

    private static DatastarResponse Respond(ExplorerCommandOutcome outcome, string projectId, ExplorerState state, WorkspaceRender render, bool streamOwnsRows) => outcome switch
    {
        ExplorerRefresh refresh => WorkspaceResponses.Success(refresh.Title, refresh.Message, render),
        ExplorerInserted inserted => Patched(inserted.Title, inserted.Message, (writer, ct) => inserted.Definition is { } definition
            ? ExplorerRenderer.PatchInsertBodyAsync(writer, projectId, state, definition, ct)
            : ValueTask.CompletedTask).Then((writer, ct) => DashboardResponses.ResetFormAsync(writer, state.InsertFormId(projectId), ct)),
        ExplorerImported imported => WorkspaceResponses.Success(imported.Title, imported.Message, render, state.ImportFormId(projectId)),
        ExplorerDocumentSaved saved => Patched(saved.Title, saved.Message, async (writer, ct) =>
        {
            await ExplorerRenderer.PatchEditorAsync(writer, projectId, state, saved.Editor, pendingOnly: false, ct);
            await writer.ExecuteScriptAsync(DatastarLiveListScript.Settle(ExplorerRoutes.RowId(saved.Editor.Document.Id)), autoRemove: true, ct);
        }),
        ExplorerDocumentRemoved removed => Patched(removed.Title, removed.Message, async (writer, ct) =>
        {
            if (!streamOwnsRows)
            {
                await writer.RemoveElementsAsync(ExplorerRoutes.RowSelector(removed.DocumentId) + $"[data-target='{state.TargetKey(projectId)}']", ct);
                await writer.RemoveElementsAsync(ExplorerRoutes.GridRowSelector(removed.DocumentId), ct);
            }
        }),
        ExplorerVersionConflict conflict => Warned(conflict.Error, (writer, ct) => conflict.Editor is { } editor
            ? ExplorerRenderer.PatchEditorAsync(writer, projectId, state, editor, pendingOnly: false, ct)
            : ValueTask.CompletedTask),
        ExplorerDeleteConflict conflict => Warned(conflict.Error, (writer, ct) => streamOwnsRows
            ? ValueTask.CompletedTask
            : render(writer, conflict.Error, ct)),
        ExplorerValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
        ExplorerApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
    };

    private static DatastarResponse Patched(string title, string message, Func<DatastarWriter, CancellationToken, ValueTask> patch) =>
        DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await patch(writer, cancellationToken);
            await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, message, title, cancellationToken);
        });

    private static DatastarResponse Warned(DashboardError error, Func<DatastarWriter, CancellationToken, ValueTask> patch) =>
        DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await patch(writer, cancellationToken);
            await DashboardResponses.PatchToastAsync(writer, error.Tone, error.Message, error.Title, cancellationToken);
        });
}

public sealed class ExplorerHydrateEndpoint(DashboardTabScopes scopes, ExplorerViewModel viewModel) : ExplorerDocumentEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "hydrate";

    protected override ValueTask<ExplorerCommandOutcome> ExecuteCommandAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ExplorerWrites.HydrateAsync(sdk, projectId, state, cancellationToken);
}

public sealed class ExplorerInsertEndpoint(DashboardTabScopes scopes, ExplorerViewModel viewModel) : ExplorerDocumentEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "insert";

    protected override ValueTask<ExplorerCommandOutcome> ExecuteCommandAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ExplorerWrites.InsertAsync(sdk, projectId, state, form.Raw("json"), cancellationToken);
}

public sealed class ExplorerUpdateEndpoint(DashboardTabScopes scopes, ExplorerViewModel viewModel) : ExplorerDocumentEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "update";

    protected override ValueTask<ExplorerCommandOutcome> ExecuteCommandAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ExplorerWrites.UpdateAsync(
            sdk,
            projectId,
            state,
            new UpdateDocumentInput(form["id"], form[ExplorerVersion.FieldName], form.Raw(ExplorerVersion.OriginalFieldName), form.Raw("json"), form["mode"]),
            cancellationToken);
}

public sealed class ExplorerDeleteEndpoint(DashboardTabScopes scopes, ExplorerViewModel viewModel) : ExplorerDocumentEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "delete";

    protected override ValueTask<ExplorerCommandOutcome> ExecuteCommandAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ExplorerWrites.DeleteAsync(sdk, projectId, state, form["id"], form[ExplorerVersion.FieldName], cancellationToken);
}
