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
        new(Id, FileCatalogStore.BucketIdFor(ProjectId, BucketName), Key, ContentType, SizeBytes, Sha256, UpdatedAt);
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
        new(FileCatalogStore.BucketIdFor(ProjectId, Name), ProjectId, FileCatalogStore.LogicalBucketName(Name), CreatedAt);
}

public sealed record ProjectFileStats(
    string ProjectId,
    long BucketCount,
    long ObjectCount,
    long TotalBytes,
    long FunctionCodeBytes = 0,
    long AppStorageBytes = 0);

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
    ObjectWriteConditions Conditions,
    string? CustomMetaJson = null,
    long MinimumReplacedBytes = 0);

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
    public ObjectListResponse ToObjectListResponse(bool includePrefixes) =>
        new(Items.Select(static item => item.ToObjectInfo()).ToArray(), NextCursor, includePrefixes ? CommonPrefixes : null);
}

public sealed record FileBucketListPage(
    IReadOnlyList<FileBucketRecord> Items,
    string? NextCursor)
{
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
    FetchBlob = 3,
    PurgePrefix = 4,
    PurgeBucket = 5,
    LegacyBridge = 6,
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
    FileCatalogConflict,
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
    FileCatalogPreconditionFailed,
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

public sealed record FileOpLogPage(
    string CatalogId,
    long HeadSeq,
    long HeadHlc,
    long OldestSeq,
    long? AfterSeqHlc,
    long ClockHlc,
    IReadOnlyList<FileOpLogRecord> Items);

public readonly record struct FileOpRejected(string Reason);

public readonly record struct FileOpOlderFormat(string Reason);

public sealed record FileReconcileHold(
    string PeerNode,
    string CatalogId,
    string ProjectId,
    string BucketName,
    string Phase,
    int Rows,
    long HeldAtMs,
    long SeenAtMs);

public readonly union CatalogRemoteApplyOutcome(
    bool,
    FileOpOlderFormat,
    FileOpRejected,
    FileCatalogStorageError);

public readonly union CatalogPopulatedOutcome(
    bool,
    FileCatalogStorageError);

public readonly record struct BaseFormatAbsent;

public readonly record struct BaseFormatAdopted(
    int Buckets,
    int Objects,
    int Generations,
    int Tombstones,
    int Deletes,
    int FailedDeletes,
    long Watermark,
    string CatalogId);

public readonly union BaseFormatAdoptOutcome(
    BaseFormatAdopted,
    BaseFormatAbsent,
    FileCatalogStorageError);

public readonly record struct FileOpLogAuthor(string Node, long LastSeq);

public readonly union CatalogOpLogAuthorsOutcome(
    IReadOnlyList<FileOpLogAuthor>,
    FileCatalogStorageError);

public readonly union CatalogOpLogPageOutcome(
    FileOpLogPage,
    FileCatalogStorageError);

public readonly record struct FileRoutesOpen;

public readonly record struct FileRoutesImporting;

public readonly record struct FileRoutesSyncing;

public readonly union FileRouteReadiness(
    FileRoutesOpen,
    FileRoutesImporting,
    FileRoutesSyncing);

public enum FileSnapshotPhase
{
    ProjectTombstones = 0,
    BucketTombstones = 1,
    ObjectTombstones = 2,
    Buckets = 3,
    Objects = 4,
    Done = 5,
}

public sealed record FileSnapshotCursor(FileSnapshotPhase Phase, string AfterBucketId, string AfterKey)
{
    public static FileSnapshotCursor Start { get; } = new(FileSnapshotPhase.ProjectTombstones, string.Empty, string.Empty);
}

public sealed record FileSnapshotPage(
    string CatalogId,
    long Horizon,
    IReadOnlyList<FileOpLogRecord> Items,
    FileSnapshotCursor Next);

public readonly union CatalogSnapshotPageOutcome(
    FileSnapshotPage,
    FileCatalogStorageError);

public sealed record FileSnapshotPageApply(
    string PeerNode,
    string CatalogId,
    FileSnapshotCursor From,
    FileSnapshotCursor Next,
    long Horizon,
    IReadOnlyList<FileOpLogRecord> Items);

public sealed record FilePeerCursor(string CatalogId, long LastSeq, long LastHlc, long CaughtUpAtMs);

public readonly union CatalogPeerCursorOutcome(
    FilePeerCursor,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly record struct FilePeerCursorAdvance(string PeerNode, string CatalogId, long Seq, long LastHlc, long? CaughtUpHlc);

public readonly record struct LegacyFileDelete(string ProjectId, string BucketName, string? ObjectKey, long Hlc, string OriginNode);

public readonly record struct LegacyBridgeOp(string OpId, string Collection, string DocId, bool IsDelete, LegacyFileDelete? Resolved);

public readonly union CatalogLegacyDeleteOutcome(
    LegacyFileDelete,
    FileCatalogNotFound,
    FileCatalogStorageError);

public readonly record struct FileJobRetry(string Reason);

public readonly union CatalogJobRunOutcome(
    bool,
    FileJobRetry);

public readonly record struct PurgeBatchProgress(bool More);

public readonly union CatalogPurgeBatchOutcome(
    PurgeBatchProgress,
    FileCatalogStorageError);

public readonly record struct RemoteApplied;

public readonly record struct RemoteSkipped;

public readonly record struct RemoteApplyFailed(string Reason);

public readonly record struct RemoteOlderFormat(string Reason);

public readonly union RemoteApplyOutcome(
    RemoteApplied,
    RemoteSkipped,
    RemoteOlderFormat,
    RemoteApplyFailed);
