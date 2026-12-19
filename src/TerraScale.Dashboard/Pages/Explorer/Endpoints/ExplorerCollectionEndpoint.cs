using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerCollectionCreateEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ExplorerViewModel viewModel) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ExplorerRoutes.Key;

    protected override string ActionPath => "collections/create";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var database = form[DatabasesRoutes.DatabaseField];
        var collection = form["collection"];
        var outcome = await DatabasesViewModel.CreateCollectionAsync(
            scope.Client,
            projectId,
            new CreateCollectionInput(database, collection, form),
            cancellationToken);
        return outcome switch
        {
            DatabaseMutated mutated => Created(scope, projectId, ExplorerState.Initial(database, collection), mutated),
            DatabaseRedirected redirected => DatastarResults.Redirect(redirected.Url),
            DatabaseValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
            DatabaseApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
        };
    }

    private DatastarResponse Created(DashboardTabScope scope, string projectId, ExplorerState state, DatabaseMutated mutated) =>
        DatastarResults.Stream(async (writer, ct) =>
        {
            var rendered = live.RenderMark();
            var model = await viewModel.LoadAsync(scope, state, null, null, ct);
            await ExplorerRenderer.PatchAsync(writer, model, ct);
            await writer.PatchSignalsAsync(
                DashboardResponses.Signals(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["_explorerView"] = "grid",
                    ["_explorerFiltersOpen"] = false,
                }),
                cancellationToken: ct);
            await DashboardResponses.RepointStreamAsync(writer, DashboardLiveFeed.WithRenderMark(model.State.StreamUrl(projectId), rendered), ct);
            await DashboardResponses.ReplaceUrlAsync(writer, model.State.PageUrl(projectId), ct);
            await writer.ExecuteScriptAsync(
                $"const dialog = document.getElementById({DashboardJson.JsString(DatabasesRoutes.CreateCollectionSlideOverId)}); if (dialog) {{ dialog.querySelector('form')?.reset(); if (dialog.open) dialog.close(); }}",
                autoRemove: true,
                ct);
            await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, mutated.Message, mutated.Title, ct);
        });
}
