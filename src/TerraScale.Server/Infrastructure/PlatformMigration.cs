using System.Text.Json.Serialization;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

[JsonConverter(typeof(JsonStringEnumConverter<MigrationPhase>))]
public enum MigrationPhase
{
    Planned,
    Snapshotted,
    Backfilled,
    Verified,
    CutOver,
    RolledBack,
}

public sealed record MigrationCheck(string Name, bool Passed, string Detail);

public sealed record CrossStoreFieldReport(
    string Field,
    string TargetCollection,
    string TargetDb,
    OnDeleteAction OnDelete,
    bool CascadeCrossesStores,
    long Orphans);

public sealed record CollectionReport(
    string Name,
    string TargetDb,
    long Documents,
    IReadOnlyList<CrossStoreFieldReport> CrossStoreFields,
    IReadOnlyList<string> DroppedRelations);

public sealed record CollectionComparison(
    string Collection,
    string SourceDb,
    string TargetDb,
    long SourceDocuments,
    long TargetDocuments,
    long Missing,
    long Extra,
    long Different,
    IReadOnlyList<string> SampleIds,
    string Digest)
{
    public bool Matches => Missing == 0 && Extra == 0 && Different == 0;
}

public sealed record MigrationReport(
    string Step,
    string RunId,
    MigrationPhase Phase,
    IReadOnlyList<MigrationCheck> Checks,
    IReadOnlyList<CollectionReport> Collections,
    IReadOnlyList<CollectionComparison> Comparisons)
{
    public bool Passed => Checks.All(static check => check.Passed) && Comparisons.All(static comparison => comparison.Matches);
}

public readonly record struct MigrationRefused(MigrationReport Report, string Reason);

public readonly record struct MigrationFailed(string Step, string Detail);

public readonly union MigrationOutcome(MigrationReport, MigrationRefused, MigrationFailed);

public sealed record SnapshotRecord(
    int Version,
    int Format,
    string DatabaseKey,
    string File,
    string Sha256,
    long SizeBytes,
    long LastSeq,
    long MaxHlc,
    long RestoreEpoch,
    DateTimeOffset TakenAt);

public sealed record BackfillCursor(string Collection, string TargetDb, string? LastId, long Copied, bool Done);

public sealed record VerifyRecord(long SourceSeq, bool Fenced, DateTimeOffset At, string Digest, long Documents);

public sealed record CutoverRecord(
    SnapshotRecord LegacyBase,
    SnapshotRecord StagedAuth,
    SnapshotRecord StagedSystem,
    long AuthBaselineSeq,
    long SystemBaselineSeq,
    long SystemRestoreEpoch,
    DateTimeOffset At);

public sealed record RollbackRecord(
    SnapshotRecord SplitAuth,
    SnapshotRecord SplitSystem,
    long AuthReplayedThrough,
    long SystemReplayedThrough,
    long Replayed,
    long SystemRestoreEpoch,
    DateTimeOffset At,
    SnapshotRecord? SplitDashboard = null);

public sealed record JournalEvent(DateTimeOffset At, string Step, string Detail);

public sealed record MigrationJournal(
    int Format,
    string RunId,
    string Node,
    string DataDirectory,
    DateTimeOffset CreatedAt,
    MigrationPhase Phase,
    IReadOnlyList<SnapshotRecord> Snapshots,
    IReadOnlyList<BackfillCursor> Backfill,
    long CaptureSeq,
    VerifyRecord? Verified,
    CutoverRecord? Cutover,
    RollbackRecord? Rollback,
    IReadOnlyList<JournalEvent> Events)
{
    public const int CurrentFormat = 1;

    public SnapshotRecord? LatestSnapshot => Snapshots.Count == 0 ? null : Snapshots[^1];

    public MigrationJournal Record(DateTimeOffset at, string step, string detail) =>
        this with { Events = [.. Events, new JournalEvent(at, step, detail)] };
}

public sealed record PlatformMigrationOptions(
    string DataDirectory,
    string RunDirectory,
    string Node,
    int BatchSize,
    TimeSpan QuietWindow,
    long? ExpectedSystemEpoch = null)
{
    public const int DefaultBatchSize = 200;

    public static readonly TimeSpan DefaultQuietWindow = TimeSpan.FromSeconds(5);
}
