using System.Text.Json.Nodes;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static class ExplorerWrites
{
    public static async ValueTask<ExplorerCommandOutcome> HydrateAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        if (state.Database.Length == 0)
        {
            return new ExplorerValidationFailed("Choose a database to hydrate.");
        }

        return await sdk.Database(projectId, state.Database).HydrateAsync(cancellationToken) switch
        {
            HydrateDatabaseResponse result => new ExplorerRefresh(
                result.Hydrated ? "Returned to active storage" : "Already hot",
                result.Hydrated
                    ? $"{result.DatabaseName} is {result.Tier} again: {DashboardFormat.Bytes(result.RawBytes)} restored."
                    : $"{result.DatabaseName} was already active."),
            ApiFailure failure => new ExplorerApiFailed(failure),
        };
    }

    public static async ValueTask<ExplorerCommandOutcome> InsertAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string jsonRaw,
        CancellationToken cancellationToken)
    {
        if (Target(sdk, projectId, state) is not { } collection)
        {
            return MissingTarget;
        }

        return ExplorerSamples.Parse(jsonRaw, preserveId: true) switch
        {
            JsonObject document => await InsertedAsync(collection, document, cancellationToken),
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
        ArgumentNullException.ThrowIfNull(input);
        if (Target(sdk, projectId, state) is not { } collection)
        {
            return MissingTarget;
        }

        if (!ExplorerRoutes.IsDocumentId(input.DocumentId))
        {
            return new ExplorerValidationFailed("Choose a document to update.");
        }

        return ExplorerVersion.Parse(input.VersionRaw) switch
        {
            DateTimeOffset version => await ExplorerDocumentSave.SaveAsync(collection, input, version, cancellationToken),
            ExplorerVersionAbsent => new ExplorerValidationFailed("The document version is missing. Copy your edits before reloading the Explorer."),
            ExplorerVersionInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<ExplorerCommandOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string documentId,
        string versionRaw,
        CancellationToken cancellationToken)
    {
        if (Target(sdk, projectId, state) is not { } collection)
        {
            return MissingTarget;
        }

        if (!ExplorerRoutes.IsDocumentId(documentId))
        {
            return new ExplorerValidationFailed("Choose a document to delete.");
        }

        return ExplorerVersion.Parse(versionRaw) switch
        {
            DateTimeOffset version => await collection.DeleteAsync(documentId, version, cancellationToken) switch
            {
                DeletedResponse => Removed("Document deleted", $"{collection.Name}/{documentId} was removed.", documentId),
                ApiFailure failure => await DeleteFailedAsync(collection, documentId, failure, cancellationToken),
            },
            ExplorerVersionAbsent => new ExplorerValidationFailed("This row was rendered without its version. Reload the Explorer and delete it again."),
            ExplorerVersionInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<ExplorerCommandOutcome> ImportAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string rawDocuments,
        string source,
        CancellationToken cancellationToken)
    {
        if (Target(sdk, projectId, state) is not { } collection)
        {
            return MissingTarget;
        }

        return ExplorerImport.Parse(rawDocuments, source) switch
        {
            ImportBatch batch => await collection.BulkInsertAsync(batch.Documents, cancellationToken) switch
            {
                BulkInsertResponse inserted => new ExplorerImported(
                    "Documents imported",
                    $"Inserted {DashboardFormat.Count(inserted.Count)} {(inserted.Count == 1 ? "document" : "documents")} from {batch.Format} into {collection.Name} in one atomic bulk insert."),
                ApiFailure failure => new ExplorerApiFailed(failure),
            },
            DocumentInputInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    public static async ValueTask<ExplorerExportOutcome> ExportAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        ExplorerExportRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Target(sdk, projectId, state) is not { } collection)
        {
            return new ExplorerExportInvalid("Choose a database and collection to export.");
        }

        if (state.InputError is { } invalid)
        {
            return new ExplorerExportInvalid(invalid);
        }

        if (state.IsSearch)
        {
            return new ExplorerExportInvalid(ExplorerRoutes.ExportSearchNote);
        }

        return state.FilterField.Length == 0
            ? await DownloadAsync(collection, state, null, request, cancellationToken)
            : await collection.GetDefinitionAsync(cancellationToken) switch
            {
                CollectionDefinition found => await DownloadAsync(collection, state, found, request, cancellationToken),
                ApiFailure failure => new ExplorerExportFailed(DashboardErrorMapper.Map(failure)),
            };
    }

    private static async ValueTask<ExplorerExportOutcome> DownloadAsync(
        CollectionClient collection,
        ExplorerState state,
        CollectionDefinition? definition,
        ExplorerExportRequest request,
        CancellationToken cancellationToken)
    {
        if (ExplorerQuery.ValidationProblem(state, definition) is { } problem)
        {
            return new ExplorerExportInvalid(problem);
        }

        var options = ExplorerQuery.Export(ExplorerQuery.Spec(state, definition), request.Format, request.Limit);
        return await collection.ExportStreamAsync(options, cancellationToken) switch
        {
            DownloadedExport download => new ExplorerExportReady(download),
            ApiFailure failure => new ExplorerExportFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<ExplorerEditorOutcome> EditorAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        string documentId,
        CancellationToken cancellationToken)
    {
        if (Target(sdk, projectId, state) is not { } collection || documentId.Length == 0)
        {
            return new ExplorerEditorUnavailable("Choose a document to edit.");
        }

        return await collection.GetAsync(documentId, cancellationToken) switch
        {
            StoredDocument document => new ExplorerEditorState(document, null, null),
            ApiFailure failure => new ExplorerEditorUnavailable(
                failure is NotFound ? $"{collection.Name}/{documentId} no longer exists." : DashboardErrorMapper.Map(failure).Message),
        };
    }

    private static readonly ExplorerValidationFailed MissingTarget = new("Choose a database and collection first.");

    private static CollectionClient? Target(TerraScaleClient sdk, string projectId, ExplorerState state)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(state);
        return state.Database.Length == 0 || state.Collection.Length == 0
            ? null
            : sdk.Database(projectId, state.Database).Collection(state.Collection);
    }

    private static async ValueTask<ExplorerCommandOutcome> InsertedAsync(CollectionClient collection, JsonObject document, CancellationToken cancellationToken) =>
        await collection.InsertAsync(document, cancellationToken) switch
        {
            StoredDocument stored => new ExplorerInserted(
                "Document inserted",
                $"{collection.Name}/{stored.Id} created at {DashboardFormat.Time(stored.CreatedAt)}.",
                await collection.GetDefinitionAsync(cancellationToken) switch
                {
                    CollectionDefinition definition => definition,
                    ApiFailure => null,
                }),
            ApiFailure failure => new ExplorerApiFailed(failure),
        };

    private static async ValueTask<ExplorerCommandOutcome> DeleteFailedAsync(
        CollectionClient collection,
        string documentId,
        ApiFailure failure,
        CancellationToken cancellationToken)
    {
        if (failure is NotFound)
        {
            return AlreadyDeleted(collection, documentId);
        }

        if (!ExplorerVersion.IsConflict(failure))
        {
            return new ExplorerApiFailed(failure);
        }

        return await collection.GetAsync(documentId, cancellationToken) switch
        {
            StoredDocument latest => new ExplorerDeleteConflict(ExplorerVersion.DeleteConflictError(failure, collection.Name, documentId), latest),
            ApiFailure { StatusCode: StatusCodes.Status404NotFound } => AlreadyDeleted(collection, documentId),
            ApiFailure readFailure => new ExplorerApiFailed(readFailure),
        };
    }

    private static ExplorerDocumentRemoved AlreadyDeleted(CollectionClient collection, string documentId) =>
        Removed("Already deleted", $"{collection.Name}/{documentId} was already deleted by another client.", documentId);

    private static ExplorerDocumentRemoved Removed(string title, string message, string documentId) => new(title, message, documentId);
}
