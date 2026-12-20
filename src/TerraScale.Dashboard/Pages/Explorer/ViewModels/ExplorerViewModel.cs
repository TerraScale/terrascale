using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public sealed class ExplorerViewModel(TimeProvider timeProvider, DashboardOptions options)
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
        var empty = new ExplorerModel(projectId, state, null, [], null, null, actionError, now, trigger)
        {
            IsPlatform = string.Equals(projectId, options.PlatformProjectId, StringComparison.Ordinal),
            CanCreateDatabase = scope.InitialProject is null || ProjectsModel.CanCreateDatabase(scope.InitialProject),
        };
        if (projectId.Length == 0)
        {
            return empty;
        }

        var requested = state.Database.Length > 0;
        var choicesTask = DatabaseTargets.ChoicesAsync(scope.Client, projectId, null, null, cancellationToken);
        var targetTask = requested
            ? DatabaseTargets.ResolveAsync(scope.Client, projectId, state.Database, state.TenantFilter, cancellationToken)
            : null;
        var openTask = requested && SchemaForms.IsName(state.Database)
            ? OpenAsync(scope.Client, projectId, state.Database, state, cancellationToken)
            : null;
        IReadOnlyList<DatabaseInfo> databases;
        DatabaseTarget? target;
        DashboardError? targetError;
        if (targetTask is not null)
        {
            await Task.WhenAll(targetTask, choicesTask);
            (target, targetError) = TargetOf(await targetTask);
            databases = await choicesTask switch
            {
                DatabaseChoices choices => choices.Items,
                ApiFailure => [],
            };
        }
        else
        {
            (target, targetError, databases) = FirstChoiceOf(await choicesTask);
        }

        if (target is null)
        {
            if (openTask is not null)
            {
                await openTask;
            }

            return empty with { Error = actionError ?? targetError, Databases = databases };
        }

        var resolved = state.For(target.Name, requested ? state.Collection : string.Empty) with { Tenant = target.TenantId ?? string.Empty };
        var model = empty with { State = resolved, Target = target, Databases = databases };
        var opened = openTask is not null && string.Equals(target.Name, state.Database, StringComparison.Ordinal)
            ? await openTask
            : await OpenAsync(scope.Client, projectId, target.Name, resolved, cancellationToken);
        return opened.Model(model, target.Name, resolved);
    }

    private static (DatabaseTarget? Target, DashboardError? Error, IReadOnlyList<DatabaseInfo> Databases) FirstChoiceOf(DatabaseChoicesOutcome outcome) => outcome switch
    {
        DatabaseChoices { Items: [var first, ..] } choices => (new DatabaseTarget(first, null), null, choices.Items),
        DatabaseChoices choices => (null, null, choices.Items),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Database unavailable" }, []),
    };

    private static (DatabaseTarget? Target, DashboardError? Error) TargetOf(DatabaseTargetOutcome outcome) => outcome switch
    {
        DatabaseTarget target => (target, null),
        DatabaseMissing { Name.Length: 0 } => (null, null),
        DatabaseMissing missing => (null, DatabaseTargets.MissingError(missing)),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Database unavailable" }),
    };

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

        if (resolved.InputError is null && ExplorerQuery.ValidationProblem(resolved, definition) is { } validation)
        {
            resolved = resolved with { InputError = validation };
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
            State = (State.Database.Length > 0 ? State : requested.For(database, string.Empty)) with { Tenant = requested.Tenant },
            Collections = Collections,
            Definition = Definition,
            Page = Page,
            Error = listed.Error ?? Error,
            Cold = Cold,
            Advice = Advice,
        };
    }
}
