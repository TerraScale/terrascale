using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public sealed class ExplorerViewModel(TimeProvider timeProvider)
{
    public async ValueTask<ExplorerModel> LoadAsync(
        DashboardTabScope scope,
        ExplorerState state,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(state);
        var now = timeProvider.GetUtcNow();
        var projectId = scope.RequireProjectId;
        var empty = new ExplorerModel(projectId, state, [], [], null, null, actionError, now, trigger);
        if (projectId.Length == 0)
        {
            return empty;
        }

        var listing = PagedListing.DatabasesAsync(scope.Client, projectId, cancellationToken);
        var requested = state.Database.Length > 0 ? OpenAsync(scope.Client, projectId, state.Database, state, cancellationToken) : null;
        var listed = await listing;
        var (databases, databasesError) = listed switch
        {
            IReadOnlyList<DatabaseInfo> items => (items, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<DatabaseInfo>)[], DashboardErrorMapper.Map(failure)),
        };
        var model = empty with { Databases = databases, Error = actionError ?? databasesError };
        var database = DashboardSelection.RequestedOrFirst(databases, state.Database, static d => d.Name);
        if (database is null)
        {
            if (requested is not null)
            {
                await requested;
            }

            return model;
        }

        var opened = requested is not null && string.Equals(database, state.Database, StringComparison.Ordinal)
            ? await requested
            : await OpenAsync(scope.Client, projectId, database, state, cancellationToken);
        return opened.Model(model, database, state);
    }

    private async Task<ExplorerOpened> OpenAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        ExplorerState state,
        CancellationToken cancellationToken)
    {
        var db = sdk.Database(projectId, database);
        return await DatabaseTiers.ProbeAsync(db, cancellationToken) switch
        {
            DatabaseBrowsable => await BrowseAsync(db, state.For(database, state.Collection), cancellationToken),
            DatabaseCold => new ExplorerOpened(state.For(database, string.Empty), [], null, null, null, true, null),
            DatabaseTierUnknown unknown => new ExplorerOpened(state.For(database, string.Empty), [], null, null, DatabaseTiers.Unknown(unknown.Error), false, null),
        };
    }

    private async Task<ExplorerOpened> BrowseAsync(DatabaseClient db, ExplorerState state, CancellationToken cancellationToken)
    {
        var listed = await db.ListCollectionsAsync(cancellationToken);
        var (collections, collectionsError) = listed switch
        {
            IReadOnlyList<CollectionDefinition> items => (items, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<CollectionDefinition>)[], DashboardErrorMapper.Map(failure)),
        };
        var name = DashboardSelection.RequestedOrFirst(collections, state.Collection, static c => c.Name);
        var definition = collections.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
        var resolved = state.For(state.Database, definition?.Name ?? string.Empty);
        if (definition is null)
        {
            return new ExplorerOpened(resolved, collections, null, null, collectionsError, false, null);
        }

        if (resolved.InputProblem is { } problem)
        {
            return new ExplorerOpened(resolved, collections, definition, null, problem, false, null);
        }

        var indexesTask = db.ListIndexesAsync(definition.Name, cancellationToken);
        var queryTask = RunTimedQueryAsync(db.Collection(definition.Name), resolved, definition, timeProvider, cancellationToken);
        await Task.WhenAll(indexesTask, queryTask);
        var (result, elapsed) = await queryTask;
        var liveIndexes = await indexesTask switch
        {
            IReadOnlyList<IndexInfo> items => items,
            ApiFailure => null,
        };
        var advice = result.Error is null
            ? ExplorerQueryAdvisor.Analyze(
                resolved,
                ExplorerQuery.Spec(resolved, definition),
                definition,
                collections,
                liveIndexes,
                result.Page,
                elapsed)
            : null;
        return new ExplorerOpened(resolved, collections, definition, result.Page, result.Error, false, advice);
    }

    private static async Task<(ExplorerResult Result, TimeSpan Elapsed)> RunTimedQueryAsync(
        CollectionClient collection,
        ExplorerState state,
        CollectionDefinition definition,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var result = await RunQueryAsync(collection, state, definition, cancellationToken);
        return (result, timeProvider.GetElapsedTime(started));
    }

    public static async Task<ExplorerResult> RunQueryAsync(
        CollectionClient collection,
        ExplorerState state,
        CollectionDefinition? definition,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(state);
        var spec = ExplorerQuery.Spec(state, definition);
        if (state.IsSearch)
        {
            var searched = await collection.SearchAsync(ExplorerQuery.Search(state, spec), cancellationToken);
            return searched switch
            {
                QueryResponse page => new ExplorerResult(page, null),
                ApiFailure failure => new ExplorerResult(null, DashboardErrorMapper.Map(failure)),
            };
        }

        var ran = await ExplorerQuery.Apply(collection.Query(), spec).RunAsync(cancellationToken);
        return ran switch
        {
            QueryResponse page => new ExplorerResult(page, null),
            ApiFailure failure => new ExplorerResult(null, DashboardErrorMapper.Map(failure)),
        };
    }

    private sealed record ExplorerOpened(
        ExplorerState State,
        IReadOnlyList<CollectionDefinition> Collections,
        CollectionDefinition? Definition,
        QueryResponse? Page,
        DashboardError? Error,
        bool Cold,
        ExplorerQueryAdvice? Advice)
    {
        public ExplorerModel Model(ExplorerModel listed, string database, ExplorerState requested) => listed with
        {
            State = State.Database.Length > 0 ? State : requested.For(database, string.Empty),
            Collections = Collections,
            Definition = Definition,
            Page = Page,
            Error = listed.Error ?? Error,
            Cold = Cold,
            Advice = Advice,
        };
    }
}
