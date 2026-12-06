using System.Globalization;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer;

public sealed record ExplorerModel(
    string ProjectId,
    ExplorerState State,
    IReadOnlyList<DatabaseInfo> Databases,
    IReadOnlyList<CollectionDefinition> Collections,
    CollectionDefinition? Definition,
    QueryResponse? Page,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent)
{
    public string ActionUrl(string action) => DashboardTabs.ActionUrl(ExplorerView.Key, action, ProjectId);

    public bool IsLive => Definition is not null && State.IsFirstPage;
}

public readonly record struct ExplorerResult(QueryResponse? Page, DashboardError? Error);

public static class ExplorerView
{
    public const string Key = "explorer";
    public const string LiveRoute = "/app/_/explorer/live";
    public const string LiveQueryRoute = "/app/_/explorer/live-query";
    public const string DocumentsId = "explorer-documents";
    public const string DocumentsSelector = "#" + DocumentsId;
    public const string LiveTotalSignal = "_explorerLiveTotal";
    public const string LiveStatusSignal = "_explorerLiveStatus";
    public const string LiveActiveSignal = "_explorerLiveActive";
    public const string FilterOpSignal = "_filterOp";
    public const string InsertFormId = "explorer-insert";
    public const string ImportFormId = "explorer-import";
    public const string ExportRoute = "/app/_/explorer/export";
    public const string PatchMode = "patch";
    public const string ReplaceMode = "replace";

    private static readonly string[] SystemFields = ["id", "createdAt", "updatedAt"];

    public static IReadOnlyList<string> System => SystemFields;

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        ExplorerState state,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var model = await LoadAsync(scope, state, now, trigger, actionError, cancellationToken);
        await PatchAsync(writer, model, cancellationToken);
    }

    public static ValueTask PatchAsync(DatastarWriter writer, ExplorerModel model, CancellationToken cancellationToken) =>
        DashboardResponses.PatchTabAsync<ExplorerTab>(
            writer,
            DashboardResponses.Parameters((nameof(ExplorerTab.Model), model)),
            cancellationToken);

    public static string RowId(string documentId) => $"doc-{documentId}";

    public static string RowSelector(string documentId) => $"#{RowId(documentId)}";

    public static string Busy(string projectId, string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([Key, projectId, action, .. keys]);

    public static bool Touches(DashboardLiveEvent live, ExplorerState state)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(state);
        return live.Kind is DashboardLiveKinds.DocumentInsert or DashboardLiveKinds.DocumentUpdate or DashboardLiveKinds.DocumentDelete
            && (state.Database.Length == 0 || string.Equals(live.Database, state.Database, StringComparison.Ordinal))
            && (state.Collection.Length == 0 || string.Equals(live.Collection, state.Collection, StringComparison.Ordinal));
    }

    public static SearchRequest SearchOf(ExplorerState state, CollectionDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new SearchRequest(
            state.Search,
            state.Limit,
            state.Offset,
            FilterOf(state, definition),
            state.Include.Count > 0 ? [.. state.Include.Select(static relation => new IncludeSpec(relation))] : null);
    }

    public static CollectionExportFormat ExportFormatOf(string raw) =>
        string.Equals(raw, "json", StringComparison.OrdinalIgnoreCase) ? CollectionExportFormat.Json : CollectionExportFormat.Ndjson;

    public static WorkspaceRender For(DashboardTabScope scope, ExplorerState state, TimeProvider timeProvider) =>
        (writer, error, cancellationToken) => RenderAsync(writer, scope, state, timeProvider.GetUtcNow(), null, error, cancellationToken);

    public static async ValueTask<ExplorerModel> LoadAsync(
        DashboardTabScope scope,
        ExplorerState state,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var projectId = scope.RequireProjectId;
        var empty = new ExplorerModel(projectId, state, [], [], null, null, actionError, now, trigger);
        if (projectId.Length == 0)
        {
            return empty;
        }

        var databasesOutcome = await scope.Client.Projects.ListDatabasesAsync(projectId, cancellationToken);
        var (databases, databasesError) = databasesOutcome switch
        {
            IReadOnlyList<DatabaseInfo> items => (items, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<DatabaseInfo>)[], DashboardErrorMapper.Map(failure)),
        };
        var database = databases.FirstOrDefault(d => string.Equals(d.Name, state.Database, StringComparison.Ordinal))?.Name
            ?? (databases.Count > 0 ? databases[0].Name : null);
        if (database is null)
        {
            return empty with { Databases = databases, Error = actionError ?? databasesError };
        }

        var db = scope.Client.Database(projectId, database);
        var collectionsOutcome = await db.ListCollectionsAsync(cancellationToken);
        var (collections, collectionsError) = collectionsOutcome switch
        {
            IReadOnlyList<CollectionDefinition> items => (items, (DashboardError?)null),
            ApiFailure failure => ((IReadOnlyList<CollectionDefinition>)[], DashboardErrorMapper.Map(failure)),
        };
        var definition = collections.FirstOrDefault(c => string.Equals(c.Name, state.Collection, StringComparison.Ordinal))
            ?? (collections.Count > 0 ? collections[0] : null);
        var resolved = state.For(database, definition?.Name ?? string.Empty);
        var result = definition is null
            ? new ExplorerResult(null, collectionsError)
            : await RunAsync(db.Collection(definition.Name), resolved, definition, cancellationToken);
        return new ExplorerModel(projectId, resolved, databases, collections, definition, result.Page, actionError ?? result.Error, now, trigger);
    }

    public static async Task<ExplorerResult> RunAsync(
        CollectionClient collection,
        ExplorerState state,
        CollectionDefinition? definition,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(state);
        if (state.IsSearch)
        {
            var searched = await collection.SearchAsync(SearchOf(state, definition), cancellationToken);
            return searched switch
            {
                QueryResponse page => new ExplorerResult(page, null),
                ApiFailure failure => new ExplorerResult(null, DashboardErrorMapper.Map(failure)),
            };
        }

        var query = collection.Query().Limit(state.Limit).Offset(state.Offset);
        if (FilterOf(state, definition) is { } filter)
        {
            query = query.Where(filter);
        }

        foreach (var relation in state.Include)
        {
            query = query.Include(relation);
        }

        query = state.Sort.StartsWith('-') ? query.SortByDesc(state.Sort[1..]) : query.SortBy(state.Sort);
        var ran = await query.RunAsync(cancellationToken);
        return ran switch
        {
            QueryResponse page => new ExplorerResult(page, null),
            ApiFailure failure => new ExplorerResult(null, DashboardErrorMapper.Map(failure)),
        };
    }

    public static FilterNode? FilterOf(ExplorerState state, CollectionDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.FilterField.Length == 0)
        {
            return null;
        }

        var field = state.FilterField;
        var text = state.FilterValue;
        var type = definition?.Fields.FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.Ordinal))?.Type;
        var op = state.FilterOp;
        return op == "neq" ? Filter.Neq(field, Value(text, type))
            : op == "gt" ? Filter.Gt(field, Value(text, type))
            : op == "gte" ? Filter.Gte(field, Value(text, type))
            : op == "lt" ? Filter.Lt(field, Value(text, type))
            : op == "lte" ? Filter.Lte(field, Value(text, type))
            : op == "in" ? Filter.In(field, Values(text, type))
            : op == "notIn" ? Filter.NotIn(field, Values(text, type))
            : op == "contains" ? Filter.Contains(field, text)
            : op == "iContains" ? Filter.IContains(field, text)
            : op == "startsWith" ? Filter.StartsWith(field, text)
            : op == "isNull" ? Filter.IsNull(field)
            : op == "isNotNull" ? Filter.IsNotNull(field)
            : Filter.Eq(field, Value(text, type));
    }

    public static FilterValue[] Values(string text, FieldType? type)
    {
        ArgumentNullException.ThrowIfNull(text);
        return [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(value => Value(value, type))];
    }

    public static FilterValue Value(string text, FieldType? type)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (type is FieldType.Text or FieldType.Ref or FieldType.DateTime)
        {
            return text;
        }

        if (type is FieldType.Bool)
        {
            return bool.TryParse(text, out var flag) ? flag : text;
        }

        if (type is FieldType.Whole)
        {
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole) ? whole : text;
        }

        if (type is FieldType.Real)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : text;
        }

        return Guess(text);
    }

    private static FilterValue Guess(string text)
    {
        if (string.Equals(text, "null", StringComparison.Ordinal))
        {
            return FilterValue.Null;
        }

        if (bool.TryParse(text, out var flag))
        {
            return flag;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
        {
            return whole;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real)
            ? real
            : text;
    }
}
