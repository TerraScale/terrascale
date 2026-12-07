using System.Diagnostics.CodeAnalysis;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed record FileObjectRecord(
    string Id,
    string BucketId,
    string ProjectId,
    string BucketName,
    string Key,
    string VersionId,
    string BlobId,
    string StorageKey,
    string ContentType,
    long SizeBytes,
    string Sha256,
    string ETag,
    string? CustomMetaJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public ObjectInfo ToObjectInfo() =>
        new(Id, BucketId, Key, ContentType, SizeBytes, Sha256, UpdatedAt);
}

public sealed record FileBucketRecord(
    string Id,
    string ProjectId,
    string Name,
    long ObjectCount,
    long TotalBytes,
    DateTimeOffset CreatedAt)
{
    public BucketInfo ToBucketInfo() =>
        new(Id, ProjectId, Name, CreatedAt);
}

public sealed record ProjectFileStats(
    string ProjectId,
    long BucketCount,
    long ObjectCount,
    long TotalBytes);

public sealed record CommitObjectInput(
    string ProjectId,
    string BucketId,
    string BucketName,
    string Key,
    string BlobId,
    string StorageKey,
    string ContentType,
    long SizeBytes,
    byte[] Sha256Bytes,
    string Sha256Hex,
    string ETag,
    uint? Crc32C,
    bool StoredRemotely,
    bool CreateOnly,
    string? CustomMetaJson = null);

[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Domain term for an object-storage record.")]
public sealed record CommitObjectResult(
    FileObjectRecord Object,
    string? ReplacedBlobId,
    string? ReplacedStorageKey);

public sealed record DeletedObjectResult(
    string Key,
    string BlobId,
    string StorageKey,
    long SizeBytes);

public sealed record DeletedBucketResult(
    string BucketId,
    string Name,
    int QueuedBlobDeletes);

public sealed record FileObjectListPage(
    IReadOnlyList<FileObjectRecord> Items,
    IReadOnlyList<string> CommonPrefixes,
    string? NextCursor)
{
    public ObjectPage ToObjectPage() =>
        new(Items.Select(static item => item.ToObjectInfo()).ToArray(), NextCursor);

    public ObjectListResponse ToObjectListResponse() =>
        new(Items.Select(static item => item.ToObjectInfo()).ToArray(), NextCursor);
}

public sealed record FileBucketListPage(
    IReadOnlyList<FileBucketRecord> Items,
    string? NextCursor)
{
    public BucketPage ToBucketPage() =>
        new(Items.Select(static item => item.ToBucketInfo()).ToArray(), NextCursor);

    public BucketListResponse ToBucketListResponse() =>
        new(Items.Select(static item => item.ToBucketInfo()).ToArray(), NextCursor);
}

public sealed record LocalCacheRecord(
    string BlobId,
    string StorageKey,
    string LocalPath,
    long SizeBytes,
    DateTimeOffset LastAccessedAt,
    int PinCount);

public enum StorageJobKind
{
    DeleteBlob = 1,
    AbortMultipart = 2,
    MirrorBlob = 3,
    PurgePrefix = 4,
}

public sealed record StorageJobRecord(
    string JobId,
    StorageJobKind Kind,
    string TargetKey,
    string? Payload,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? LastError);

public enum FileOpKind
{
    BucketPut = 1,
    BucketDelete = 2,
    ObjectPut = 3,
    ObjectDelete = 4,
    ProjectPurge = 5,
}

public sealed record FileOpLogRecord(
    long Seq,
    long Hlc,
    string OriginNode,
    FileOpKind Kind,
    string ProjectId,
    string BucketId,
    string? ObjectKey,
    string? BlobId,
    string? StorageKey,
    string? PayloadJson);

public readonly record struct FileCatalogNotFound(string Message);

public readonly record struct FileCatalogConflict(string Message);

public readonly record struct FileCatalogValidation(string Message);

public readonly record struct FileCatalogPreconditionFailed(string Message);

public readonly record struct FileCatalogStorageError(string Message);

public readonly union CatalogBucketCreateOutcome(
    FileBucketRecord,
    FileCatalogConflict,
    FileCatalogValidation,
    FileCatalogStorageError);

public readonly union CatalogBucketLookupOutcome(
    FileBucketRecord,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly union CatalogBucketPageOutcome(
    FileBucketListPage,
    FileCatalogStorageError);

public readonly union CatalogBucketDeleteOutcome(
    DeletedBucketResult,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly union CatalogObjectCommitOutcome(
    CommitObjectResult,
    FileCatalogPreconditionFailed,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly union CatalogObjectLookupOutcome(
    FileObjectRecord,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly union CatalogObjectPageOutcome(
    FileObjectListPage,
    FileCatalogStorageError);

public readonly union CatalogObjectDeleteOutcome(
    DeletedObjectResult,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly union CatalogProjectStatsOutcome(
    ProjectFileStats,
    FileCatalogStorageError);

public readonly union CatalogProjectsStatsOutcome(
    IReadOnlyList<ProjectFileStats>,
    FileCatalogStorageError);

public readonly union CatalogUnitOutcome(
    bool,
    FileCatalogStorageError);

public readonly union CatalogJobsOutcome(
    IReadOnlyList<StorageJobRecord>,
    FileCatalogStorageError);

public readonly union CatalogCacheListOutcome(
    IReadOnlyList<LocalCacheRecord>,
    FileCatalogStorageError);

public readonly union CatalogCacheLookupOutcome(
    LocalCacheRecord,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly union CatalogOpLogOutcome(
    IReadOnlyList<FileOpLogRecord>,
    FileCatalogStorageError);
