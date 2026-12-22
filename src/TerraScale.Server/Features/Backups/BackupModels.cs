namespace TerraScale.Server.Features.Backups;

public static class BackupStatus
{
    public const string Completed = "completed";

    public const string Failed = "failed";
}

public static class BackupBackend
{
    public const string S3 = "s3";

    public const string Local = "local";
}

public static class BackupFormat
{
    public const string Full = "full";

    public const string Incremental = "incremental";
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
    public string Format { get; init; } = BackupFormat.Full;

    public string? BaseBackupId { get; init; }

    public string? ParentBackupId { get; init; }

    public int ChainDepth { get; init; }
}

public sealed record BackupSchedule(
    bool Enabled,
    int IntervalHours,
    int RetentionCount,
    int RetentionDays,
    string? DayOfWeek = null,
    int? HourUtc = null)
{
    public static BackupSchedule From(BackupConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new BackupSchedule(
            config.ScheduleEnabled,
            (int)Math.Round(config.ScheduleInterval.TotalHours),
            Math.Min(config.RetentionCount, config.MaxPerDatabase),
            config.RetentionDays,
            config.ScheduleDayOfWeek?.ToString(),
            config.ScheduleHourUtc ?? (config.ScheduleDayOfWeek.HasValue ? 0 : null));
    }
}

public sealed record BackupListResponse(IReadOnlyList<BackupInfo> Items, BackupSchedule? Schedule = null);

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

public sealed record RestoreEpochInfo(
    string DatabaseKey,
    long Epoch,
    string? BackupId,
    string? RestoredByNode,
    long RestoredHlc,
    DateTimeOffset? RestoredAt);

public sealed record BackupRecord(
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
    string? Label)
{
    public string Format { get; init; } = BackupFormat.Full;

    public string? BaseBackupId { get; init; }

    public string? ParentBackupId { get; init; }

    public int ChainDepth { get; init; }
}

public readonly record struct BackupNotFound(string Message);

public readonly record struct BackupInvalid(string Message);

public readonly record struct BackupConflict(string Message, bool EmptyDatabase = false);

public readonly record struct BackupCorrupt(string Message);

public readonly record struct BackupTooLarge(string Message);

public readonly record struct BackupStorageFailure(string Message);

public readonly record struct BackupUploadRefused(DateTimeOffset RetryAt);

public readonly record struct BackupRemoved(string Id);

public readonly record struct BackupRestoreApplied(string DatabaseKey, long RestoreEpoch, long LastSeq, long MaxHlc);

public readonly union BackupCreateOutcome(BackupInfo, BackupInvalid, BackupConflict, BackupTooLarge, BackupUploadRefused, BackupStorageFailure);

public readonly union BackupListOutcome(BackupListResponse, BackupStorageFailure);

public readonly union BackupLookupOutcome(BackupInfo, BackupNotFound, BackupStorageFailure);

public readonly union BackupRestoreOutcome(
    RestoreBackupResponse,
    BackupNotFound,
    BackupConflict,
    BackupCorrupt,
    BackupTooLarge,
    BackupStorageFailure);

public readonly union BackupDeleteOutcome(BackupDeletedResponse, BackupNotFound, BackupStorageFailure);

public readonly union BackupDownloadOutcome(BackupDownload, BackupNotFound, BackupConflict, BackupCorrupt, BackupStorageFailure);

public readonly union BackupRecordOutcome(BackupRemoved, BackupStorageFailure);

public readonly union RestoreEpochOutcome(RestoreEpochInfo, BackupStorageFailure);

public readonly union BackupApplyOutcome(BackupRestoreApplied, BackupConflict, BackupCorrupt, BackupStorageFailure);
