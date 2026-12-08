using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int LegacyBucketLookupLimit = 10;

    private bool _legacyDocsExist;

    private async ValueTask RetireLegacyDocumentAfterDeleteAsync(string collection, string docId, CancellationToken cancellationToken)
    {
        if (!Volatile.Read(ref _legacyDocsExist))
        {
            return;
        }

        if (await DeleteLegacyDocumentAsync(collection, docId, cancellationToken) is FileCatalogStorageError failure)
        {
            LogLegacyRetireFailed(_logger, collection, docId, failure.Message);
        }
    }

    private async ValueTask<CatalogUnitOutcome> RetireLegacyBucketAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        if (!Volatile.Read(ref _legacyDocsExist))
        {
            return true;
        }

        var where = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(projectId, ServerJson.Options)),
                new FilterNode(FilterOperator.Eq, "name", JsonSerializer.SerializeToElement(name, ServerJson.Options)),
            ]);
        var page = await _engine.QueryAsync(
            SystemStore.SystemDb,
            LegacyBucketsCollection,
            new QueryRequest(Where: where, Limit: LegacyBucketLookupLimit, IncludeTotal: false),
            cancellationToken);
        var lookup = UnwrapLegacyPage(page);
        if (lookup is FileCatalogStorageError lookupFailure)
        {
            return new FileCatalogStorageError($"Failed to look up legacy bucket '{name}': {lookupFailure.Message}");
        }

        IReadOnlyList<StoredDocument> docs = lookup switch
        {
            IReadOnlyList<StoredDocument> found => found,
            FileCatalogNotFound => [],
            FileCatalogStorageError => [],
        };

        for (var i = 0; i < docs.Count; i++)
        {
            if (await DeleteLegacyDocumentAsync(LegacyBucketsCollection, docs[i].Id, cancellationToken) is FileCatalogStorageError failure)
            {
                return failure;
            }
        }

        return true;
    }

    private async ValueTask<CatalogUnitOutcome> DeleteLegacyDocumentAsync(string collection, string docId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(docId))
        {
            return true;
        }

        var deleted = await _engine.DeleteDocumentAsync(SystemStore.SystemDb, collection, docId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => true,
            DocumentNotFound => true,
            CollectionNotFound => true,
            ForeignKeyFailure fk => new FileCatalogStorageError($"Failed to retire legacy {collection} document '{docId}': {fk.Detail}"),
            StorageFailure s => new FileCatalogStorageError($"Failed to retire legacy {collection} document '{docId}': {s.Detail}"),
        };
    }

    public static bool IsLegacyFileCollection(string collection) =>
        string.Equals(collection, LegacyObjectsCollection, StringComparison.Ordinal)
        || string.Equals(collection, LegacyBucketsCollection, StringComparison.Ordinal);

    public async ValueTask<CatalogLegacyDeleteOutcome> ResolveLegacyDeleteAsync(
        string collection,
        string docId,
        long hlc,
        string originNode,
        CancellationToken cancellationToken)
    {
        var read = await ReadLegacyDocumentAsync(collection, docId, cancellationToken);
        return read switch
        {
            StoredDocument doc when string.Equals(collection, LegacyBucketsCollection, StringComparison.Ordinal) => LegacyBucketDelete(doc, null, hlc, originNode),
            StoredDocument doc => await ResolveLegacyObjectDeleteAsync(doc, hlc, originNode, cancellationToken),
            FileCatalogNotFound missing => missing,
            FileCatalogStorageError failure => failure,
        };
    }

    private async ValueTask<CatalogLegacyDeleteOutcome> ResolveLegacyObjectDeleteAsync(
        StoredDocument doc,
        long hlc,
        string originNode,
        CancellationToken cancellationToken)
    {
        if (ReadOptionalString(doc, "bucket_id") is not { Length: > 0 } legacyBucketId || ReadOptionalString(doc, "object_key") is not { Length: > 0 } rawKey)
        {
            return new FileCatalogNotFound($"Legacy object '{doc.Id}' names no bucket or key.");
        }

        var read = await ReadLegacyDocumentAsync(LegacyBucketsCollection, legacyBucketId, cancellationToken);
        return read switch
        {
            StoredDocument bucketDoc => LegacyBucketDelete(bucketDoc, rawKey.Replace('\\', '/').TrimStart('/'), hlc, originNode),
            FileCatalogNotFound missing => missing,
            FileCatalogStorageError failure => failure,
        };
    }

    private static CatalogLegacyDeleteOutcome LegacyBucketDelete(StoredDocument bucketDoc, string? objectKey, long hlc, string originNode) =>
        ReadOptionalString(bucketDoc, "project_id") is { Length: > 0 } projectId && ReadOptionalString(bucketDoc, "name") is { Length: > 0 } name
            ? new LegacyFileDelete(projectId, name, objectKey, hlc, originNode)
            : new FileCatalogNotFound($"Legacy bucket '{bucketDoc.Id}' has no project or name.");

    private async ValueTask<LegacyDocumentOutcome> ReadLegacyDocumentAsync(
        string collection,
        string docId,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(docId))
        {
            return new FileCatalogNotFound($"'{docId}' is not a document id.");
        }

        var found = await _engine.GetDocumentAsync(SystemStore.SystemDb, collection, docId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => doc,
            DocumentNotFound => new FileCatalogNotFound($"Legacy {collection} document '{docId}' does not exist."),
            CollectionNotFound => new FileCatalogNotFound($"Legacy collection {collection} does not exist."),
            EngineValidationFailure => new FileCatalogNotFound($"'{docId}' is not a legacy {collection} document id."),
            StorageFailure s => new FileCatalogStorageError($"Failed to read legacy {collection} document '{docId}': {s.Detail}"),
        };
    }

    private async ValueTask<CatalogFlagOutcome> LegacyProjectExistsAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return false;
        }

        var found = await _engine.GetDocumentAsync(SystemStore.SystemDb, LegacyProjectsCollection, projectId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument => true,
            DocumentNotFound => false,
            CollectionNotFound => true,
            EngineValidationFailure => false,
            StorageFailure s => new FileCatalogStorageError($"Failed to read legacy project '{projectId}': {s.Detail}"),
        };
    }

    [LoggerMessage(EventId = 4181, Level = LogLevel.Warning, Message = "The catalog delete committed but retiring legacy {Collection} document {DocId} failed: {Reason}; the newer catalog tombstone keeps the file deleted")]
    private static partial void LogLegacyRetireFailed(ILogger logger, string collection, string docId, string reason);
}
