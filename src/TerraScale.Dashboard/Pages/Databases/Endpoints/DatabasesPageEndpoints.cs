using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Databases.Views;
using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

internal static class DatabasesRenderer
{
    public static async ValueTask RenderAsync(
        DatabasesViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DatabasesQuery query,
        bool interactive,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken,
        DashboardTabScopes? scopes = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(scope);
        var model = await viewModel.LoadAsync(scope.Client, scope.RequireProjectId, view, query, interactive, trigger, actionError, cancellationToken);
        model = (await model.WithDirectoryDetailsAsync(scope.Client, view, cancellationToken)) with
        {
            CanCreateDatabase = scope.InitialProject is null || ProjectsModel.CanCreateDatabase(scope.InitialProject),
            UserId = scope.User.Id,
        };
        await DashboardResponses.PatchTabAsync<DatabasesTab>(
            writer,
            DashboardResponses.Parameters((nameof(DatabasesTab.Model), model)),
            cancellationToken);
        if (model.Canonical is { } canonical)
        {
            await writer.ExecuteScriptAsync(canonical.ReplaceScript(), autoRemove: true, cancellationToken);
        }
    }

    public static WorkspaceRender For(DatabasesViewModel viewModel, DashboardTabScope scope, WorkspaceView view, string database, string collection = "") =>
        (writer, error, cancellationToken) => RenderAsync(
            viewModel,
            writer,
            scope,
            view,
            DatabasesQuery.From(view).WithDatabase(database) with { Collection = collection },
            false,
            null,
            error,
            cancellationToken);
}

public sealed class DatabasesTabEndpoint : WorkspaceTabEndpoint
{
    private readonly DashboardTabScopes _scopes;
    private readonly DatabasesViewModel _viewModel;

    public DatabasesTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DatabasesViewModel viewModel) : base(scopes, live)
    {
        _scopes = scopes;
        _viewModel = viewModel;
    }

    protected override string TabKey => DatabasesRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        return DatabasesRenderer.RenderAsync(_viewModel, writer, scope, view, DatabasesQuery.From(view), true, null, null, cancellationToken, _scopes);
    }
}

public sealed class DatabasesStreamEndpoint : WorkspaceStreamEndpoint
{
    private readonly DashboardTabScopes _scopes;
    private readonly DatabasesViewModel _viewModel;

    public DatabasesStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DatabasesViewModel viewModel) : base(scopes, live)
    {
        _scopes = scopes;
        _viewModel = viewModel;
    }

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
        return DatabasesRenderer.RenderAsync(_viewModel, writer, scope, view, DatabasesQuery.From(view), false, trigger, null, cancellationToken, _scopes);
    }
}
