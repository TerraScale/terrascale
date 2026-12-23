using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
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
