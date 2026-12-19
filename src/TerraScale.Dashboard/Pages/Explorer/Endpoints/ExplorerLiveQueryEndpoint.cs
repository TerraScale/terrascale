using System.Globalization;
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
        var view = DashboardUrls.Query(HttpContext, ExplorerRoutes.ViewQuery);
        var includeCards = !string.Equals(view, ExplorerRoutes.GridView, StringComparison.Ordinal);
        var includeGrid = !string.Equals(view, ExplorerRoutes.CardsView, StringComparison.Ordinal);
        var initialSnapshot = DashboardUrls.Query(HttpContext, ExplorerRoutes.SnapshotQuery);
        return scopes.RespondStreamAsync(HttpContext, ExplorerRoutes.Key, scope => OpenAsync(scope, state, includeCards, includeGrid, initialSnapshot, cancellationToken), cancellationToken);
    }

    private async ValueTask<DatastarResponse> OpenAsync(
        DashboardTabScope scope,
        ExplorerState state,
        bool includeCards,
        bool includeGrid,
        string initialSnapshot,
        CancellationToken cancellationToken)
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
            CollectionDefinition definition => Stream(scope, projectId, database, state, definition, includeCards, includeGrid, initialSnapshot),
            ApiFailure when state.FilterField.Length == 0 => Stream(scope, projectId, database, state, null, includeCards, includeGrid, initialSnapshot),
            ApiFailure failure => DatastarResults.Stream((writer, ct) =>
                StatusAsync(writer, false, $"Filter unavailable · {DashboardErrorMapper.Map(failure).Message}", ct)),
        };
    }

    private DatastarResponse Stream(
        DashboardTabScope scope,
        string projectId,
        DatabaseClient database,
        ExplorerState state,
        CollectionDefinition? definition,
        bool includeCards,
        bool includeGrid,
        string initialSnapshot)
    {
        if (ExplorerQuery.ValidationProblem(state, definition) is { } problem)
        {
            return WorkspaceResponses.Invalid(problem);
        }

        return DatastarResults.Stream(async (writer, ct) =>
        {
            DatastarLiveList<LiveRows, LiveRowView>? list = includeCards
                ? new DatastarLiveList<LiveRows, LiveRowView>(writer, View(projectId, state), timeProvider)
                : null;
            LiveGrid? grid = includeGrid
                ? new LiveGrid(writer, projectId, state, definition, timeProvider, initialSnapshot, emitSignals: list is null)
                : null;
            DatastarLiveListOutcome outcome;
            await using (var session = ExplorerLive.OpenSession(database))
            {
                using var query = ExplorerLive.OpenQuery(session, state, definition);
                if (list is not null && grid is not null)
                {
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var cards = list.RunAsync(query, lifetime.Token).AsTask();
                    var table = grid.RunAsync(query, lifetime.Token).AsTask();
                    var finished = await Task.WhenAny(cards, table);
                    if (finished == cards || !finished.IsCompletedSuccessfully)
                    {
                        await lifetime.CancelAsync();
                    }

                    await Task.WhenAll(cards, table);
                    outcome = await cards;
                }
                else
                {
                    outcome = list is not null
                        ? await list.RunAsync(query, ct)
                        : await grid!.RunAsync(query, ct);
                }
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
        DatastarLiveList<LiveRows, LiveRowView>? list,
        LiveGrid? grid,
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
                    var label = trigger is null ? "Live · change feed" : "Live · updated";
                    if (grid is not null)
                    {
                        await grid.ShowAsync(page.Items, page.Total, label, ct);
                    }

                    if (list is not null)
                    {
                        await list.ShowAsync(page.Items, page.Total, label, ct);
                    }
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

    private sealed class LiveGrid(
        DatastarWriter writer,
        string projectId,
        ExplorerState state,
        CollectionDefinition? definition,
        TimeProvider timeProvider,
        string initialSnapshot,
        bool emitSignals) : IDatastarBatch
    {
        private const string BodySelector = "#" + ExplorerRoutes.GridBodyId;
        private readonly DatastarThrottle throttle = new(timeProvider, DatastarThrottle.LiveInterval);
        private IReadOnlyList<string>? columns;
        private IReadOnlyList<StoredDocument> shown = [];
        private IReadOnlyList<StoredDocument> pending = [];
        private long? total;
        private string status = "Live · subscribed";
        private int changes;
        private bool synced;

        public TimeSpan? Due => throttle.Due;

        public async ValueTask<DatastarLiveListOutcome> RunAsync(LiveQuery query, CancellationToken cancellationToken)
        {
            try
            {
                await using var stream = query.ChangesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
                while (await DatastarHeartbeat.NextAsync(writer, stream, timeProvider, cancellationToken, this))
                {
                    var rejected = await (stream.Current switch
                    {
                        LiveReset reset => QueueReset(reset.Result.Items, reset.Result.Total, "Live · subscribed"),
                        LiveDelta delta => QueueDelta(query.Current.Items, delta),
                        LiveFailed failed => FailedAsync(failed.Error, cancellationToken),
                    });
                    if (rejected is { } error)
                    {
                        return new DatastarLiveListRejected(error);
                    }

                    if (throttle.IsDue)
                    {
                        await FlushAsync(cancellationToken);
                    }
                }

                if (throttle.Due is not null)
                {
                    await FlushAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new DatastarLiveListCompleted();
            }

            return new DatastarLiveListCompleted();
        }

        public async ValueTask ShowAsync(IReadOnlyList<StoredDocument> items, long? count, string label, CancellationToken cancellationToken)
        {
            await QueueReset(items, count, label);
            await FlushAsync(cancellationToken);
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            var next = ExplorerRoutes.GridColumns(definition, pending);
            if (!synced
                && initialSnapshot.Length > 0
                && string.Equals(initialSnapshot, ExplorerRoutes.GridSnapshotHash(next, pending, total), StringComparison.Ordinal))
            {
                columns = next;
                shown = pending;
                synced = true;
            }
            else
            {
                await RenderItemsAsync(pending, next, cancellationToken);
                synced = true;
            }

            if (emitSignals)
            {
                var stamp = timeProvider.GetUtcNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                var label = changes == 0 ? status : $"Live · {(changes == 1 ? "1 change" : $"{changes.ToString(CultureInfo.InvariantCulture)} changes")} at {stamp}";
                await SignalsAsync(total, label, active: true, cancellationToken);
            }

            changes = 0;
            throttle.Flushed();
        }

        private ValueTask<LiveError?> QueueReset(IReadOnlyList<StoredDocument> items, long? count, string label)
        {
            pending = items;
            total = count;
            status = label;
            changes = 0;
            throttle.Mark();
            return ValueTask.FromResult<LiveError?>(null);
        }

        private ValueTask<LiveError?> QueueDelta(IReadOnlyList<StoredDocument> items, LiveDelta delta)
        {
            pending = items;
            total = delta.Total ?? total;
            changes += delta.Ops.Count;
            throttle.Mark();
            return ValueTask.FromResult<LiveError?>(null);
        }

        private async ValueTask<LiveError?> FailedAsync(LiveError error, CancellationToken cancellationToken)
        {
            if (!error.Retryable)
            {
                return error;
            }

            if (emitSignals)
            {
                await SignalsAsync(null, "Reconnecting…", active: false, cancellationToken);
            }

            return null;
        }

        private async ValueTask RenderItemsAsync(IReadOnlyList<StoredDocument> items, IReadOnlyList<string> next, CancellationToken cancellationToken)
        {
            if (ReferenceEquals(items, shown) && columns is not null && columns.SequenceEqual(next, StringComparer.Ordinal))
            {
                return;
            }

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

        private ValueTask SignalsAsync(long? count, string label, bool active, CancellationToken cancellationToken)
        {
            var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [ExplorerRoutes.LiveStatusSignal] = label,
                [ExplorerRoutes.LiveActiveSignal] = active,
            };
            if (count is { } value)
            {
                signals[ExplorerRoutes.LiveTotalSignal] = value;
            }

            return writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: cancellationToken);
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
