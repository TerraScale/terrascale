using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Databases.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

internal static class DatabasesRenderer
{
    public static async ValueTask RenderAsync(
        DatabasesViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        string requestedDatabase,
        string requestedCollection,
        string requestedRange,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(scope);
        var model = await viewModel.LoadAsync(scope.Client, scope.RequireProjectId, requestedDatabase, requestedCollection, requestedRange, trigger, actionError, cancellationToken);
        await DashboardResponses.PatchTabAsync<DatabasesTab>(
            writer,
            DashboardResponses.Parameters((nameof(DatabasesTab.Model), model)),
            cancellationToken);
    }

    public static WorkspaceRender For(DatabasesViewModel viewModel, DashboardTabScope scope, string database, string collection) =>
        (writer, error, cancellationToken) => RenderAsync(viewModel, writer, scope, database, collection, DatabasesRoutes.DefaultRange, null, error, cancellationToken);
}

public sealed class DatabasesTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DatabasesViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        return DatabasesRenderer.RenderAsync(viewModel, writer, scope, view[DatabasesRoutes.DatabaseField], view[DatabasesRoutes.CollectionField], view[DatabasesRoutes.RangeField], null, null, cancellationToken);
    }
}

public sealed class DatabasesStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DatabasesViewModel viewModel)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => DatabasesRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        return DatabasesRenderer.RenderAsync(viewModel, writer, scope, view[DatabasesRoutes.DatabaseField], view[DatabasesRoutes.CollectionField], view[DatabasesRoutes.RangeField], trigger, null, cancellationToken);
    }
}
