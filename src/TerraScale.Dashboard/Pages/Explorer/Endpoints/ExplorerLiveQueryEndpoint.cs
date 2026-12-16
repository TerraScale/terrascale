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
        if (scope.ProjectId is not { Length: > 0 } projectId || !ExplorerRoutes.IsTarget(state) || state.Collection.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project, database and collection to follow live results.");
        }

        if (state.InputError is { } invalid)
        {
            return WorkspaceResponses.Invalid(invalid);
        }

        var database = scope.Client.Database(projectId, state.Database);
        return await database.GetCollectionAsync(state.Collection, cancellationToken) switch
        {
            CollectionDefinition definition => Stream(scope, projectId, database, state, definition),
            ApiFailure when state.FilterField.Length == 0 => Stream(scope, projectId, database, state, null),
            ApiFailure failure => DatastarResults.Stream((writer, ct) =>
                StatusAsync(writer, false, $"Filter unavailable · {DashboardErrorMapper.Map(failure).Message}", ct)),
        };
    }

    private DatastarResponse Stream(
        DashboardTabScope scope,
        string projectId,
        DatabaseClient database,
        ExplorerState state,
        CollectionDefinition? definition)
    {
        if (ExplorerQuery.ValidationProblem(state, definition) is { } problem)
        {
            return WorkspaceResponses.Invalid(problem);
        }

        var view = View(projectId, state);
        return DatastarResults.Stream(async (writer, ct) =>
        {
            var list = new DatastarLiveList<LiveRows, LiveRowView>(writer, view, timeProvider);
            var grid = new LiveGrid(writer, projectId, state, definition);
            DatastarLiveListOutcome outcome;
            await using (var session = ExplorerLive.OpenSession(database))
            {
                using var query = ExplorerLive.OpenQuery(session, state, definition);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var cards = list.RunAsync(query, lifetime.Token).AsTask();
                var table = grid.RunAsync(query, lifetime.Token);
                var finished = await Task.WhenAny(cards, table);
                if (finished == cards || !finished.IsCompletedSuccessfully)
                {
                    await lifetime.CancelAsync();
                }

                await Task.WhenAll(cards, table);
                outcome = await cards;
            }

            await (outcome switch
            {
                DatastarLiveListCompleted => ValueTask.CompletedTask,
                DatastarLiveListRejected => FallbackAsync(writer, scope, list, grid, database.Collection(state.Collection), state, definition, ct),
            });
        });
    }

    private async ValueTask FallbackAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DatastarLiveList<LiveRows, LiveRowView> list,
        LiveGrid grid,
        CollectionClient collection,
        ExplorerState state,
        CollectionDefinition? definition,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await StatusAsync(writer, true, "Live · change feed", cancellationToken);
        await feed.FollowAsync(
            writer,
            scope,
            async (target, trigger, ct) =>
            {
                var result = await ExplorerViewModel.RunQueryAsync(collection, state, definition, ct);
                if (result.Page is { } page)
                {
                    await grid.ShowAsync(page.Items, ct);
                    await list.ShowAsync(page.Items, page.Total, trigger is null ? "Live · change feed" : "Live · updated", ct);
                }
                else
                {
                    await StatusAsync(target, false, $"Refresh failed · {result.Error?.Message}", ct);
                }
            },
            live => ExplorerRoutes.Touches(live, state),
            includeProjectDocuments: true,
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
            ExplorerRoutes.LiveStatusSignal,
            ExplorerRoutes.LiveActiveSignal);

    private static ValueTask StatusAsync(DatastarWriter writer, bool active, string status, CancellationToken cancellationToken) =>
        writer.PatchSignalsAsync(
            DashboardResponses.Signals(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [ExplorerRoutes.LiveStatusSignal] = status,
                [ExplorerRoutes.LiveActiveSignal] = active,
            }),
            cancellationToken: cancellationToken);

    private sealed class LiveGrid(DatastarWriter writer, string projectId, ExplorerState state, CollectionDefinition? definition)
    {
        private const string BodySelector = "#" + ExplorerRoutes.GridBodyId;
        private IReadOnlyList<string>? columns;
        private IReadOnlyList<StoredDocument> shown = [];

        public async Task RunAsync(LiveQuery query, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var change in query.ChangesAsync(cancellationToken))
                {
                    await (change switch
                    {
                        LiveReset reset => ShowAsync(reset.Result.Items, cancellationToken),
                        LiveDelta => ShowAsync(query.Current.Items, cancellationToken),
                        LiveFailed => ValueTask.CompletedTask,
                    });
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        public async ValueTask ShowAsync(IReadOnlyList<StoredDocument> items, CancellationToken cancellationToken)
        {
            if (ReferenceEquals(items, shown) && columns is not null)
            {
                return;
            }

            var next = ExplorerRoutes.GridColumns(definition, items);
            var headerChanged = columns is null || !columns.SequenceEqual(next, StringComparer.Ordinal);
            if (headerChanged)
            {
                columns = next;
                await PatchAsync([], "#explorer-grid-table thead", DatastarPatchMode.Inner, header: true, cancellationToken);
            }

            if (headerChanged || shown.Count == 0 || items.Count == 0)
            {
                await PatchAsync(items, BodySelector, DatastarPatchMode.Inner, header: false, cancellationToken);
            }
            else
            {
                await PatchRowsAsync(items, cancellationToken);
            }

            shown = items;
        }

        private async ValueTask PatchRowsAsync(IReadOnlyList<StoredDocument> items, CancellationToken cancellationToken)
        {
            var previous = shown.ToDictionary(static row => row.Id, StringComparer.Ordinal);
            var wanted = items.Select(static row => row.Id).ToHashSet(StringComparer.Ordinal);
            var retained = shown.Select(static row => row.Id).Where(wanted.Contains);
            var reordered = !retained.SequenceEqual(items.Select(static row => row.Id).Where(previous.ContainsKey), StringComparer.Ordinal);
            if (reordered)
            {
                await PatchAsync(items, BodySelector, DatastarPatchMode.Inner, header: false, cancellationToken);
                return;
            }

            foreach (var id in previous.Keys)
            {
                if (!wanted.Contains(id))
                {
                    await writer.RemoveElementsAsync($"#{ExplorerRoutes.GridRowId(id)}", cancellationToken);
                }
            }

            string? after = null;
            foreach (var row in items)
            {
                var selector = $"#{ExplorerRoutes.GridRowId(row.Id)}";
                if (!previous.TryGetValue(row.Id, out var before))
                {
                    var mode = after is null ? DatastarPatchMode.Prepend : DatastarPatchMode.After;
                    await PatchAsync([row], after ?? BodySelector, mode, header: false, cancellationToken);
                }
                else if (!ReferenceEquals(row, before))
                {
                    await PatchAsync([row], selector, DatastarPatchMode.Replace, header: false, cancellationToken);
                }

                after = selector;
            }
        }

        private ValueTask PatchAsync(
            IReadOnlyList<StoredDocument> items,
            string selector,
            DatastarPatchMode mode,
            bool header,
            CancellationToken cancellationToken) =>
            writer.PatchComponentAsync<LiveGridRowView>(
                DashboardResponses.Parameters(
                    (nameof(LiveGridRowView.ProjectId), projectId),
                    (nameof(LiveGridRowView.State), state),
                    (nameof(LiveGridRowView.Columns), columns),
                    (nameof(LiveGridRowView.Items), items),
                    (nameof(LiveGridRowView.Header), header)),
                selector,
                mode,
                cancellationToken);
    }
}
