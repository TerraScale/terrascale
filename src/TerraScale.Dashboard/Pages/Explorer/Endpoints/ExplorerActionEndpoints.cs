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
        var outcome = await ExecuteCommandAsync(scope.Client, projectId, state, form, cancellationToken);
        return Respond(outcome, state, ExplorerRenderer.For(viewModel, scope, state));
    }

    protected abstract ValueTask<ExplorerCommandOutcome> ExecuteCommandAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        DashboardForm form,
        CancellationToken cancellationToken);

    private static DatastarResponse Respond(ExplorerCommandOutcome outcome, ExplorerState state, WorkspaceRender render) => outcome switch
    {
        ExplorerMutated mutated => WorkspaceResponses.Success(mutated.Title, mutated.Message, render, mutated.ResetFormId),
        ExplorerDocumentSaved saved => Saved(saved, state, render),
        ExplorerVersionConflict conflict => Conflict(conflict, state, render),
        ExplorerValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
        ExplorerApiFailed failed => WorkspaceResponses.Failure(failed.Failure, render),
    };

    private static DatastarResponse Saved(ExplorerDocumentSaved saved, ExplorerState state, WorkspaceRender render) =>
        DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await render(writer, null, cancellationToken);
            await ExplorerRenderer.PatchEditorAsync(writer, saved.Collection, state.Include, saved.Editor, cancellationToken);
            await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, saved.Message, saved.Title, cancellationToken);
        });

    private static DatastarResponse Conflict(ExplorerVersionConflict conflict, ExplorerState state, WorkspaceRender render) =>
        DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await render(writer, conflict.Error, cancellationToken);
            if (conflict.Editor is { } editor)
            {
                await ExplorerRenderer.PatchEditorAsync(writer, conflict.Collection, state.Include, editor, cancellationToken);
            }

            await DashboardResponses.PatchToastAsync(writer, conflict.Error.Tone, conflict.Error.Message, conflict.Error.Title, cancellationToken);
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
        ExplorerViewModel.HydrateAsync(sdk, projectId, state, cancellationToken);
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
        ExplorerViewModel.InsertAsync(sdk, projectId, state, form.Raw("json"), cancellationToken);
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
        ExplorerViewModel.UpdateAsync(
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
        ExplorerViewModel.DeleteAsync(sdk, projectId, state, form["id"], cancellationToken);
}
