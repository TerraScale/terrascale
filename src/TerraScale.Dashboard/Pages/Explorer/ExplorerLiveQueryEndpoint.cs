using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer;

public sealed class ExplorerLiveQueryEndpoint(DashboardTabScopes scopes, DashboardLiveFeed feed, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    private const string QueryName = "explorer";

    private static readonly LiveSessionOptions Options = new() { MaxReconnectAttempts = 8 };

    public override void Configure()
    {
        Get(ExplorerView.LiveQueryRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var state = ExplorerState.From(WorkspaceView.FromRequest(HttpContext, ExplorerView.Key)) with { Offset = 0 };
        return scopes.RespondStreamAsync(HttpContext, ExplorerView.Key, scope => OpenAsync(scope, state, cancellationToken), cancellationToken);
    }

    private async ValueTask<DatastarResponse> OpenAsync(DashboardTabScope scope, ExplorerState state, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId || state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project, database and collection to follow live results.");
        }

        var database = scope.Client.Database(projectId, state.Database);
        var listed = await database.ListCollectionsAsync(cancellationToken);
        var definition = listed switch
        {
            IReadOnlyList<CollectionDefinition> items => items.FirstOrDefault(c => string.Equals(c.Name, state.Collection, StringComparison.Ordinal)),
            ApiFailure => null,
        };
        var view = View(projectId, state);
        return DatastarResults.Stream(async (writer, ct) =>
        {
            DatastarLiveListOutcome outcome;
            await using (var session = database.Live(Options))
            {
                using var query = Open(session, state, definition);
                outcome = await new DatastarLiveList<DocumentList, LiveRow>(writer, view, timeProvider).RunAsync(query, ct);
            }

            await (outcome switch
            {
                DatastarLiveListCompleted => ValueTask.CompletedTask,
                DatastarLiveListRejected rejected => FallbackAsync(writer, scope, database.Collection(state.Collection), state, definition, rejected.Error, ct),
            });
        });
    }

    private static LiveQuery Open(LiveClient session, ExplorerState state, CollectionDefinition? definition)
    {
        if (state.IsSearch)
        {
            return session.Search(QueryName, state.Collection, ExplorerView.SearchOf(state, definition));
        }

        return session.Query(QueryName, state.Collection, builder =>
        {
            var configured = builder.Limit(state.Limit).Total();
            if (ExplorerView.FilterOf(state, definition) is { } filter)
            {
                configured = configured.Where(filter);
            }

            foreach (var relation in state.Include)
            {
                configured = configured.Include(relation);
            }

            return state.Sort.StartsWith('-') ? configured.SortByDesc(state.Sort[1..]) : configured.SortBy(state.Sort);
        });
    }

    private async ValueTask FallbackAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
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
        var view = View(scope.RequireProjectId, state);
        await feed.FollowAsync(
            writer,
            scope,
            async (target, trigger, ct) =>
            {
                var result = await ExplorerView.RunAsync(collection, state, definition, ct);
                if (result.Page is { } page)
                {
                    await target.PatchComponentAsync<DocumentList>(
                        view.ListParameters(page.Items, new Dictionary<string, string>(StringComparer.Ordinal)),
                        ExplorerView.DocumentsSelector,
                        DatastarPatchMode.Outer,
                        ct);
                }

                await StatusAsync(
                    target,
                    result.Page?.Total,
                    result.Error is { } failure ? $"Refresh failed · {failure.Message}" : trigger is null ? "Live · change feed" : $"Live · {trigger.Kind}",
                    ct);
            },
            live => ExplorerView.Touches(live, state),
            cancellationToken);
    }

    private static DatastarLiveListView View(string projectId, ExplorerState state) =>
        new(
            ExplorerView.DocumentsSelector,
            ExplorerView.RowSelector,
            (items, flash) => DashboardResponses.Parameters(
                (nameof(DocumentList.Items), items),
                (nameof(DocumentList.ProjectId), projectId),
                (nameof(DocumentList.State), state),
                (nameof(DocumentList.Flash), flash)),
            (row, flash) => DashboardResponses.Parameters(
                (nameof(LiveRow.Document), row),
                (nameof(LiveRow.ProjectId), projectId),
                (nameof(LiveRow.State), state),
                (nameof(LiveRow.Flash), flash)),
            ExplorerView.LiveTotalSignal,
            ExplorerView.LiveStatusSignal);

    private static ValueTask StatusAsync(DatastarWriter writer, long? total, string status, CancellationToken cancellationToken)
    {
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal) { [ExplorerView.LiveStatusSignal] = status };
        if (total is { } count)
        {
            signals[ExplorerView.LiveTotalSignal] = count;
        }

        return writer.PatchSignalsAsync(DashboardResponses.Signals(signals), cancellationToken: cancellationToken);
    }
}
