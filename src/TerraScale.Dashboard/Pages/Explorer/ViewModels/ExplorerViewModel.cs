using System.Globalization;
using System.Text.Json.Nodes;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public sealed class ExplorerViewModel(TimeProvider timeProvider)
{
    private static readonly SubscribeOptions SubscribeOptions = new() { Reconnect = true, MaxReconnectAttempts = 10 };

    private static readonly LiveSessionOptions LiveOptions = new() { MaxReconnectAttempts = 8 };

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
            : await RunQueryAsync(db.Collection(definition.Name), resolved, definition, cancellationToken);
        return new ExplorerModel(projectId, resolved, databases, collections, definition, result.Page, actionError ?? result.Error, now, trigger);
    }

    public static async Task<ExplorerResult> RunQueryAsync(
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

    public static async ValueTask<ExplorerCommandOutcome> InsertAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string jsonRaw,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        if (state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return new ExplorerValidationFailed("Choose a database and collection first.");
        }

        var collection = sdk.Database(projectId, state.Database).Collection(state.Collection);
        return ExplorerSamples.Parse(jsonRaw) switch
        {
            JsonObject document => MapInsert(await collection.InsertAsync(document, cancellationToken), collection.Name),
            DocumentInputInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<ExplorerCommandOutcome> UpdateAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        UpdateDocumentInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(input);
        if (state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return new ExplorerValidationFailed("Choose a database and collection first.");
        }

        if (input.DocumentId.Length == 0)
        {
            return new ExplorerValidationFailed("Choose a document to update.");
        }

        var collection = sdk.Database(projectId, state.Database).Collection(state.Collection);
        return ExplorerVersion.Parse(input.VersionRaw) switch
        {
            DateTimeOffset version => await SaveAsync(collection, input, version, cancellationToken),
            ExplorerVersionAbsent => await SaveAsync(collection, input, null, cancellationToken),
            ExplorerVersionInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<ExplorerCommandOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string documentId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        if (state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return new ExplorerValidationFailed("Choose a database and collection first.");
        }

        if (documentId.Length == 0)
        {
            return new ExplorerValidationFailed("Choose a document to delete.");
        }

        var collection = sdk.Database(projectId, state.Database).Collection(state.Collection);
        return await collection.DeleteAsync(documentId, cancellationToken) switch
        {
            DeletedResponse => new ExplorerMutated("Document deleted", $"{collection.Name}/{documentId} was removed."),
            ApiFailure failure => new ExplorerApiFailed(failure),
        };
    }

    public static async ValueTask<ExplorerCommandOutcome> ImportAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string rawDocuments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        if (state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return new ExplorerValidationFailed("Choose a database and collection first.");
        }

        var collection = sdk.Database(projectId, state.Database).Collection(state.Collection);
        return ExplorerImport.Parse(rawDocuments) switch
        {
            ImportBatch batch => MapImport(await collection.BulkInsertAsync(batch.Documents, cancellationToken), collection.Name, batch),
            DocumentInputInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<ExplorerExportOutcome> ExportAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string formatRaw,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        if (state.Database.Length == 0 || state.Collection.Length == 0)
        {
            return new ExplorerExportInvalid("Choose a database and collection to export.");
        }

        var collection = sdk.Database(projectId, state.Database).Collection(state.Collection);
        CollectionDefinition? definition = state.FilterField.Length == 0
            ? null
            : await collection.GetDefinitionAsync(cancellationToken) switch
            {
                CollectionDefinition found => found,
                ApiFailure => null,
            };
        var options = new CollectionExportOptions
        {
            Format = ExplorerRoutes.ExportFormatOf(formatRaw),
            Where = FilterOf(state, definition),
            Sort = [state.Sort.StartsWith('-') ? new SortSpec(state.Sort[1..], SortDirection.Desc) : new SortSpec(state.Sort)],
        };
        return await collection.ExportStreamAsync(options, cancellationToken) switch
        {
            DownloadedExport download => new ExplorerExportReady(download),
            ApiFailure failure => new ExplorerExportFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static Task<SubscribeCollectionOutcome> SubscribeAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        return sdk.Database(projectId, state.Database).Collection(state.Collection).SubscribeAsync(SubscribeOptions, cancellationToken);
    }

    public static string SubscriptionEndReason(SubscriptionEnd end) => end switch
    {
        SubscriptionClosed closed => closed.Reason,
        ApiFailure failure => DashboardErrorMapper.Map(failure).Message,
    };

    public static async ValueTask<ExplorerLiveQueryTarget> OpenLiveQueryTargetAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        var database = sdk.Database(projectId, state.Database);
        var listed = await database.ListCollectionsAsync(cancellationToken);
        CollectionDefinition? definition = listed switch
        {
            IReadOnlyList<CollectionDefinition> items => items.FirstOrDefault(c => string.Equals(c.Name, state.Collection, StringComparison.Ordinal)),
            ApiFailure => null,
        };
        return new ExplorerLiveQueryTarget(database, definition);
    }

    public static LiveClient OpenLiveSession(DatabaseClient database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Live(LiveOptions);
    }

    public static LiveQuery OpenLiveQuery(LiveClient session, ExplorerState state, CollectionDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(state);
        if (state.IsSearch)
        {
            return session.Search(ExplorerRoutes.LiveQueryName, state.Collection, SearchOf(state, definition));
        }

        return session.Query(ExplorerRoutes.LiveQueryName, state.Collection, builder =>
        {
            var configured = builder.Limit(state.Limit).Total();
            if (FilterOf(state, definition) is { } filter)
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

    private static async ValueTask<ExplorerCommandOutcome> SaveAsync(
        CollectionClient collection,
        UpdateDocumentInput input,
        DateTimeOffset? expected,
        CancellationToken cancellationToken)
    {
        var parsed = ExplorerSamples.Parse(input.JsonRaw);
        var replace = string.Equals(input.Mode, ExplorerRoutes.ReplaceMode, StringComparison.Ordinal);
        return parsed switch
        {
            JsonObject document when replace => await MapReplaceAsync(
                await ReplaceAsync(collection, input.DocumentId, document, expected, cancellationToken),
                collection,
                input.DocumentId,
                cancellationToken),
            JsonObject changes => await MapUpdateAsync(
                await collection.UpdateAsync(input.DocumentId, changes, new UpdateOptions { ExpectedUpdatedAt = expected }, cancellationToken),
                collection,
                input.DocumentId,
                cancellationToken),
            DocumentInputInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    private static Task<UpsertDocumentOutcome> ReplaceAsync(
        CollectionClient collection,
        string id,
        JsonObject document,
        DateTimeOffset? expected,
        CancellationToken cancellationToken) =>
        expected is { } version
            ? collection.UpsertAsync(id, document, version, cancellationToken)
            : collection.UpsertAsync(id, document, cancellationToken);

    private static ExplorerCommandOutcome MapInsert(InsertDocumentOutcome outcome, string collection) => outcome switch
    {
        StoredDocument document => new ExplorerMutated(
            "Document inserted",
            $"{collection}/{document.Id} created at {DashboardFormat.Time(document.CreatedAt)}.",
            ExplorerRoutes.InsertFormId),
        ApiFailure failure => new ExplorerApiFailed(failure),
    };

    private static ValueTask<ExplorerCommandOutcome> MapReplaceAsync(
        UpsertDocumentOutcome outcome,
        CollectionClient collection,
        string id,
        CancellationToken cancellationToken) => outcome switch
    {
        StoredDocument document => ValueTask.FromResult<ExplorerCommandOutcome>(new ExplorerDocumentSaved(
            "Document replaced",
            $"{collection.Name}/{document.Id} replaced with PUT at {DashboardFormat.Time(document.UpdatedAt)}.",
            collection.Name,
            document)),
        ApiFailure failure => MapWriteFailureAsync(failure, collection, id, cancellationToken),
    };

    private static ValueTask<ExplorerCommandOutcome> MapUpdateAsync(
        UpdateDocumentOutcome outcome,
        CollectionClient collection,
        string id,
        CancellationToken cancellationToken) => outcome switch
    {
        StoredDocument document => ValueTask.FromResult<ExplorerCommandOutcome>(new ExplorerDocumentSaved(
            "Document updated",
            $"{collection.Name}/{document.Id} updated at {DashboardFormat.Time(document.UpdatedAt)}.",
            collection.Name,
            document)),
        ApiFailure failure => MapWriteFailureAsync(failure, collection, id, cancellationToken),
    };

    private static async ValueTask<ExplorerCommandOutcome> MapWriteFailureAsync(
        ApiFailure failure,
        CollectionClient collection,
        string id,
        CancellationToken cancellationToken)
    {
        if (!ExplorerVersion.IsConflict(failure))
        {
            return new ExplorerApiFailed(failure);
        }

        var error = ExplorerVersion.ConflictError(failure, collection.Name, id);
        StoredDocument? latest = await collection.GetAsync(id, cancellationToken) switch
        {
            StoredDocument document => document,
            ApiFailure => null,
        };
        return new ExplorerVersionConflict(error, collection.Name, latest);
    }

    private static ExplorerCommandOutcome MapImport(BulkInsertOutcome outcome, string collection, ImportBatch batch) => outcome switch
    {
        BulkInsertResponse inserted => new ExplorerMutated(
            "Documents imported",
            $"Inserted {DashboardFormat.Count(inserted.Count)} {(inserted.Count == 1 ? "document" : "documents")} from {batch.Format} into {collection} in one atomic bulk insert.",
            ExplorerRoutes.ImportFormId),
        ApiFailure failure => new ExplorerApiFailed(failure),
    };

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
