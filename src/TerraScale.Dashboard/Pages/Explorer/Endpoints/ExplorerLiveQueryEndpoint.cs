using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerLiveQueryEndpoint(DashboardTabScopes scopes, DashboardLiveFeed feed, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(ExplorerRoutes.LiveQueryRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var state = ExplorerState.From(WorkspaceView.FromRequest(HttpContext, ExplorerRoutes.Key)) with { Offset = 0 };
        return scopes.RespondStreamAsync(HttpContext, ExplorerRoutes.Key, scope => OpenAsync(scope, state, cancellationToken), cancellationToken);
    }

    private async ValueTask<DatastarResponse> OpenAsync(DashboardTabScope scope, ExplorerState state, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId || state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project, database and collection to follow live results.");
        }

        if (state.InputError is { } invalid)
        {
            return WorkspaceResponses.Invalid(invalid);
        }

        var target = await ExplorerLive.OpenTargetAsync(scope.Client, projectId, state, cancellationToken);
        var view = View(projectId, state);
        return DatastarResults.Stream(async (writer, ct) =>
        {
            var list = new DatastarLiveList<LiveRows, LiveRowView>(writer, view, timeProvider);
            DatastarLiveListOutcome outcome;
            await using (var session = ExplorerLive.OpenSession(target.Database))
            {
                using var query = ExplorerLive.OpenQuery(session, state, target.Definition);
                outcome = await list.RunAsync(query, ct);
            }

            await (outcome switch
            {
                DatastarLiveListCompleted => ValueTask.CompletedTask,
                DatastarLiveListRejected rejected => FallbackAsync(writer, scope, list, target.Database.Collection(state.Collection), state, target.Definition, rejected.Error, ct),
            });
        });
    }

    private async ValueTask FallbackAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DatastarLiveList<LiveRows, LiveRowView> list,
        CollectionClient collection,
        ExplorerState state,
        CollectionDefinition? definition,
        LiveError error,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await StatusAsync(writer, null, $"Live · change feed ({error.Code})", cancellationToken);
        await feed.FollowAsync(
            writer,
            scope,
            async (target, trigger, ct) =>
            {
                var result = await ExplorerViewModel.RunQueryAsync(collection, state, definition, ct);
                await (result.Page is { } page
                    ? list.ShowAsync(page.Items, page.Total, trigger is null ? "Live · change feed" : $"Live · {trigger.Kind}", ct)
                    : StatusAsync(target, null, $"Refresh failed · {result.Error?.Message}", ct));
            },
            live => ExplorerRoutes.Touches(live, state),
            true,
            cancellationToken);
    }

    private static DatastarLiveListView View(string projectId, ExplorerState state) =>
        new(
            ExplorerRoutes.DocumentsId,
            ExplorerRoutes.RowId,
            ExplorerRoutes.RowViewId,
            (items, flash) => DashboardResponses.Parameters(
                (nameof(LiveRows.Items), items),
                (nameof(LiveRows.ProjectId), projectId),
                (nameof(LiveRows.State), state),
                (nameof(LiveRows.Flash), flash)),
            (row, flash) => DashboardResponses.Parameters(
                (nameof(LiveRow.Document), row),
                (nameof(LiveRow.ProjectId), projectId),
                (nameof(LiveRow.State), state),
                (nameof(LiveRow.Flash), flash)),
            ExplorerRoutes.LiveTotalSignal,
            ExplorerRoutes.LiveStatusSignal);

    private static ValueTask StatusAsync(DatastarWriter writer, long? total, string status, CancellationToken cancellationToken)
    {
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal) { [ExplorerRoutes.LiveStatusSignal] = status };
        if (total is { } count)
        {
            signals[ExplorerRoutes.LiveTotalSignal] = count;
        }

        return writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: cancellationToken);
    }
}
