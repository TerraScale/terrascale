namespace TerraScale.Sdk;

public static class StorageTiers
{
    public const string Hot = "hot";

    public const string Cold = "cold";
}

public sealed record DatabaseStorageStatus(
    string DatabaseKey,
    string ProjectId,
    string DatabaseName,
    string Tier,
    bool TieringEnabled,
    long LocalBytes,
    long LastSeq,
    long MaxHlc,
    long RawBytes,
    long CompressedBytes,
    string? RawSha256,
    string? S3Key,
    DateTimeOffset? LastEvictedAt,
    string? LastEvictedNode,
    long RestoreEpoch);

public sealed record EvictDatabaseResponse(
    string DatabaseKey,
    string DatabaseName,
    string Tier,
    string S3Key,
    long LastSeq,
    long MaxHlc,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    string CompressedSha256,
    long RestoreEpoch,
    DateTimeOffset EvictedAt);

public static class BackupStatuses
{
    public const string Completed = "completed";

    public const string Failed = "failed";
}

public static class BackupBackends
{
    public const string S3 = "s3";

    public const string Local = "local";
}

public sealed record CreateBackupRequest(string? Label = null);

public sealed record BackupInfo(
    string Id,
    string ProjectId,
    string DatabaseName,
    string DatabaseKey,
    string Status,
    string StorageBackend,
    string ObjectKey,
    long RawBytes,
    long CompressedBytes,
    string? RawSha256,
    string? CompressedSha256,
    long LastSeq,
    long MaxHlc,
    string CreatedByNode,
    string? Label,
    DateTimeOffset CreatedAt)
{
    public string Format { get; init; } = "full";

    public int ChainDepth { get; init; }

    public string? BaseBackupId { get; init; }

    public string? ParentBackupId { get; init; }
}

public sealed record BackupSchedule(
    bool Enabled,
    int IntervalHours,
    int RetentionCount,
    int RetentionDays,
    string? DayOfWeek = null,
    int? HourUtc = null);

public sealed record BackupList(IReadOnlyList<BackupInfo> Items, BackupSchedule? Schedule = null);

public sealed record RestoreBackupResponse(
    string BackupId,
    string DatabaseName,
    string DatabaseKey,
    long RestoreEpoch,
    long LastSeq,
    long MaxHlc,
    long RawBytes,
    string RawSha256,
    string RestoredByNode,
    DateTimeOffset RestoredAt);

public sealed record BackupDeletedResponse(string Id, bool Deleted = true);
