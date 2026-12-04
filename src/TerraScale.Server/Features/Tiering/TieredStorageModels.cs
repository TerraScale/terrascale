namespace TerraScale.Server.Features.Tiering;

public static class StorageTier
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

public sealed record TieredManifest(
    string DatabaseKey,
    long Hlc,
    long LastSeq,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    string CompressedSha256,
    long RestoreEpoch,
    string EvictedByNode,
    DateTimeOffset EvictedAt,
    string Format = TieredManifest.CurrentFormat)
{
    public const string CurrentFormat = "zstd-1";

    public string? SnapshotKey { get; init; }
}

public sealed record DatabaseStorageState(
    string DatabaseKey,
    string ProjectId,
    string DatabaseName,
    string Tier,
    long LastSeq,
    long MaxHlc,
    long RawBytes,
    long CompressedBytes,
    string? RawSha256,
    string? S3Key,
    DateTimeOffset? LastEvictedAt,
    string? LastEvictedNode,
    long RestoreEpoch)
{
    public string NodeId { get; init; } = string.Empty;

    public string? ManifestKey { get; init; }

    public bool Legacy { get; init; }
}

public readonly record struct TierDisabled(string Message);

public readonly record struct TierNotFound(string DatabaseKey, string Message);

public readonly record struct TierNotInColdStore(string DatabaseKey);

public readonly record struct TierAlreadyHot(string DatabaseKey, string Path);

public readonly record struct TierEvictConflict(string DatabaseKey, string Message);

public readonly record struct TierInvalidDatabase(string DatabaseKey, string Message);

public readonly record struct TierSnapshotCorrupt(string DatabaseKey, string Reason);

public readonly record struct TierSnapshotStale(string DatabaseKey, long ManifestEpoch, long CurrentEpoch);

public readonly record struct TierTombstoned(string DatabaseKey, long TombstoneHlc, long ManifestHlc);

public readonly record struct TierStorageFailure(string Message);

public readonly record struct TierHydrated(
    string DatabaseKey,
    string Path,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    long LastSeq,
    long Hlc,
    long RestoreEpoch);

public readonly record struct TierStateMissing(string DatabaseKey);

public readonly record struct TierStateSaved(string DatabaseKey);

public readonly record struct TierPurged(string DatabaseKey, int ObjectsDeleted);

public readonly record struct LocalDatabaseEvicted(string DatabaseKey);

public readonly record struct LocalDatabaseChanged(string DatabaseKey, long ExpectedLastSeq, long ActualLastSeq);

public readonly union LocalEvictOutcome(LocalDatabaseEvicted, LocalDatabaseChanged, TierStorageFailure);

public readonly union StorageStatusOutcome(DatabaseStorageStatus, TierStorageFailure);

public readonly union TierEvictOutcome(
    EvictDatabaseResponse,
    TierNotFound,
    TierEvictConflict,
    TierInvalidDatabase,
    TierDisabled,
    TierStorageFailure);

public readonly union TierHydrateOutcome(
    TierHydrated,
    TierNotInColdStore,
    TierAlreadyHot,
    TierSnapshotCorrupt,
    TierSnapshotStale,
    TierTombstoned,
    TierDisabled,
    TierStorageFailure);

public readonly union TierStateLookupOutcome(DatabaseStorageState, TierStateMissing, TierStorageFailure);

public readonly union TierStateWriteOutcome(TierStateSaved, TierStorageFailure);

public readonly union TierStateListOutcome(IReadOnlyList<DatabaseStorageState>, TierStorageFailure);

public readonly union TierPurgeOutcome(TierPurged, TierStorageFailure);
