using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Databases.Views;
using TerraScale.Endpoints.Datastar;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

public sealed class CollectionCreateEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "collections/create";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.CreateCollectionAsync(
            scope.Client,
            projectId,
            new CreateCollectionInput(form[DatabasesRoutes.DatabaseField], form["collection"], form),
            cancellationToken);
}

public sealed class CollectionDropEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "collections/drop";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.DropCollectionAsync(
            scope.Client,
            projectId,
            form[DatabasesRoutes.DatabaseField],
            form["collection"],
            cancellationToken);
}

public sealed class CollectionDescriptionEndpoint(DashboardTabScopes scopes) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override string ActionPath => "collections/description";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var database = form[DatabasesRoutes.DatabaseField];
        var collection = form["collection"];
        if (database.Length == 0 || !SchemaForms.IsName(collection) || !form.Contains("description") || !form.Contains("expectedDescription"))
        {
            return WorkspaceResponses.Invalid("Reopen the collection and try saving the description again.");
        }

        var result = await scope.Client.Database(projectId, database).Collection(collection)
            .SetDescriptionAsync(form["description"], form["expectedDescription"], cancellationToken);
        return result switch
        {
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
            CollectionDefinition saved => DatastarResults.Stream(async (writer, ct) =>
            {
                var panel = CollectionDescriptionPanel.ElementId(projectId, database, saved.Name);
                await writer.PatchComponentAsync<CollectionDescriptionPanel>(
                    DashboardResponses.Parameters(
                        (nameof(CollectionDescriptionPanel.ProjectId), projectId),
                        (nameof(CollectionDescriptionPanel.Database), database),
                        (nameof(CollectionDescriptionPanel.Collection), saved),
                        (nameof(CollectionDescriptionPanel.CanEdit), true)),
                    $"#{panel}",
                    DatastarPatchMode.Outer, ct);
                await writer.ExecuteScriptAsync(
                    $"{{ const panel = document.getElementById({DashboardJson.JsString(panel)}); const preview = panel && document.getElementById(panel.id + '-preview'); "
                    + "if (preview) preview.title = preview.textContent = panel.querySelector('.ts-collection-summary')?.textContent ?? ''; }",
                    autoRemove: true, ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, saved.Name,
                    saved.Description is null ? "Description removed" : "Description saved", ct);
            }),
        };
    }
}
