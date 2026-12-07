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

public sealed class FieldAddEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "fields/add";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.AddFieldAsync(
            scope.Client,
            projectId,
            new AddFieldInput(form[DatabasesRoutes.DatabaseField], form["collection"], form),
            cancellationToken);
}

public sealed class RelationAddEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "relations/add";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.AddRelationAsync(
            scope.Client,
            projectId,
            new AddRelationInput(
                form[DatabasesRoutes.DatabaseField],
                form["collection"],
                form["name"],
                form["target"],
                form["localField"],
                form["targetField"],
                SchemaForms.Flag(form, "many")),
            cancellationToken);
}

public sealed class IndexCreateEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "indexes/create";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.CreateIndexAsync(
            scope.Client,
            projectId,
            new CreateIndexInput(
                form[DatabasesRoutes.DatabaseField],
                form["collection"],
                form["name"],
                form["fields"],
                SchemaForms.Flag(form, "unique")),
            cancellationToken);
}

public sealed class IndexDropEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "indexes/drop";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.DropIndexAsync(
            scope.Client,
            projectId,
            new DropIndexInput(form[DatabasesRoutes.DatabaseField], form["collection"], form["index"]),
            cancellationToken);
}

public sealed class FieldDropEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "fields/drop";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.DropFieldAsync(
            scope.Client,
            projectId,
            new DropFieldInput(form[DatabasesRoutes.DatabaseField], form["collection"], form["field"]),
            cancellationToken);
}

public sealed class RelationDropEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "relations/drop";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        DatabasesViewModel.DropRelationAsync(
            scope.Client,
            projectId,
            new DropRelationInput(form[DatabasesRoutes.DatabaseField], form["collection"], form["relation"]),
            cancellationToken);
}
