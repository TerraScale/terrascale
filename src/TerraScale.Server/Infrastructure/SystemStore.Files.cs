using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int MaxObjectUpsertAttempts = 4;

    private static readonly string PrefixUpperBound = char.ConvertFromUtf32(0x10FFFF);

    public async ValueTask<BucketCreateOutcome> CreateBucketAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Bucket name must match ^[a-z][a-z0-9_]{0,62}$.");
        }
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["name"] = trimmed,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, BucketsCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToBucketInfo(doc),
            UniqueConstraintFailure => new SystemConflict($"Bucket '{trimmed}' already exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<BucketListOutcome> ListBucketsAsync(string projectId, CancellationToken cancellationToken)
    {
        var page = await ListBucketsAsync(projectId, new PageRequest(CursorPagination.DefaultLimit, 0), cancellationToken);
        return page switch
        {
            BucketPage listed => (BucketListOutcome)listed.Items,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<BucketPageOutcome> ListBucketsAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            BucketsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                Sort: [new SortSpec("name")],
                Limit: page.Limit,
                Offset: page.Offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new BucketPage(
                r.Items.Select(ToBucketInfo).ToArray(),
                CursorPagination.NextCursor(page, r.Items.Count, r.Total)),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<BucketLookupOutcome> GetBucketByNameAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "name", ToElement(name)),
            ]);
        var res = await engine.QueryAsync(SystemDb, BucketsCol, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => ToBucketInfo(r.Items[0]),
            QueryResponse => new SystemNotFound($"Bucket '{name}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> DeleteBucketAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var lookup = await GetBucketByNameAsync(projectId, name, cancellationToken);
        return lookup switch
        {
            BucketInfo info => await RemoveBucketRecordAsync(info.Id, cancellationToken),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    public ValueTask<ObjectRecordOutcome> UpsertObjectMetadataAsync(
        string bucketId,
        string key,
        string contentType,
        long sizeBytes,
        string sha256,
        CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["bucket_id"] = bucketId,
            ["object_key"] = key,
            ["content_type"] = contentType,
            ["size_bytes"] = sizeBytes,
            ["sha256"] = sha256,
        });
        return UpsertObjectAttemptAsync(bucketId, key, payload, attempt: 1, cancellationToken);
    }

    private async ValueTask<ObjectRecordOutcome> UpsertObjectAttemptAsync(
        string bucketId,
        string key,
        JsonElement payload,
        int attempt,
        CancellationToken cancellationToken)
    {
        var existing = await GetObjectMetadataAsync(bucketId, key, cancellationToken);
        return existing switch
        {
            ObjectInfo current => await WriteObjectDocumentAsync(bucketId, key, payload, current.Id, attempt, cancellationToken),
            SystemNotFound => await WriteObjectDocumentAsync(bucketId, key, payload, null, attempt, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<ObjectRecordOutcome> WriteObjectDocumentAsync(
        string bucketId,
        string key,
        JsonElement payload,
        string? existingId,
        int attempt,
        CancellationToken cancellationToken)
    {
        var write = existingId is { } id
            ? await engine.UpdateDocumentAsync(SystemDb, ObjectsCol, id, payload, partial: false, cancellationToken)
            : await engine.InsertDocumentAsync(SystemDb, ObjectsCol, payload, cancellationToken: cancellationToken);
        return write switch
        {
            StoredDocument doc => ToObjectInfo(doc),
            UniqueConstraintFailure u => await RetryObjectUpsertAsync(bucketId, key, payload, attempt, u.Detail, cancellationToken),
            DocumentNotFound dnf => await RetryObjectUpsertAsync(bucketId, key, payload, attempt, dnf.Id, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ObjectRecordOutcome> RetryObjectUpsertAsync(
        string bucketId,
        string key,
        JsonElement payload,
        int attempt,
        string detail,
        CancellationToken cancellationToken) =>
        attempt < MaxObjectUpsertAttempts
            ? await UpsertObjectAttemptAsync(bucketId, key, payload, attempt + 1, cancellationToken)
            : new SystemStorageError($"Concurrent object metadata write did not settle: {detail}");

    public async ValueTask<ObjectListOutcome> ListObjectsAsync(string bucketId, string? prefix, CancellationToken cancellationToken)
    {
        var page = await ListObjectsAsync(bucketId, prefix, new PageRequest(CursorPagination.DefaultLimit, 0), cancellationToken);
        return page switch
        {
            ObjectPage listed => (ObjectListOutcome)listed.Items,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ObjectPageOutcome> ListObjectsAsync(
        string bucketId,
        string? prefix,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        FilterNode filter = new(FilterOperator.Eq, "bucket_id", ToElement(bucketId));
        if (prefix is { Length: > 0 })
        {
            filter = new FilterNode(
                FilterOperator.And,
                Children:
                [
                    filter,
                    new FilterNode(FilterOperator.Gte, "object_key", ToElement(prefix)),
                    new FilterNode(FilterOperator.Lt, "object_key", ToElement(prefix + PrefixUpperBound)),
                ]);
        }

        var res = await engine.QueryAsync(
            SystemDb,
            ObjectsCol,
            new QueryRequest(Where: filter, Sort: [new SortSpec("object_key")], Limit: page.Limit, Offset: page.Offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new ObjectPage(
                r.Items.Select(ToObjectInfo).ToArray(),
                CursorPagination.NextCursor(page, r.Items.Count, r.Total)),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ObjectLookupOutcome> GetObjectMetadataAsync(string bucketId, string key, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "bucket_id", ToElement(bucketId)),
                new FilterNode(FilterOperator.Eq, "object_key", ToElement(key)),
            ]);
        var res = await engine.QueryAsync(SystemDb, ObjectsCol, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => ToObjectInfo(r.Items[0]),
            QueryResponse => new SystemNotFound($"Object '{key}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> DeleteObjectMetadataAsync(string bucketId, string key, CancellationToken cancellationToken)
    {
        var meta = await GetObjectMetadataAsync(bucketId, key, cancellationToken);
        return meta switch
        {
            ObjectInfo info => await RemoveObjectRecordAsync(info, cancellationToken),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeleteRecordOutcome> RemoveObjectRecordAsync(ObjectInfo meta, CancellationToken cancellationToken)
    {
        var key = meta.Key;
        var del = await engine.DeleteDocumentAsync(SystemDb, ObjectsCol, meta.Id, cancellationToken);
        return del switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound($"Object '{key}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DeleteRecordOutcome> RemoveBucketRecordAsync(string bucketId, CancellationToken cancellationToken)
    {
        var del = await engine.DeleteDocumentAsync(SystemDb, BucketsCol, bucketId, cancellationToken);
        return del switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound("Bucket not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
