using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private static (IReadOnlyList<CollectionDefinition> Items, string? Failure) Split(CollectionsRead read) =>
        read switch
        {
            IReadOnlyList<CollectionDefinition> items => (items, null),
            StepFailure failure => ([], failure.Detail),
        };

    private static (IReadOnlyList<StoredDocument> Items, string? Failure) Split(PageRead read) =>
        read switch
        {
            IReadOnlyList<StoredDocument> items => (items, null),
            CollectionMissing => ([], null),
            StepFailure failure => ([], failure.Detail),
        };

    private static (IReadOnlyList<VersionedDocument> Items, string? Failure) Split(VersionsRead read) =>
        read switch
        {
            IReadOnlyList<VersionedDocument> items => (items, null),
            StepFailure failure => ([], failure.Detail),
        };

    private static (IReadOnlyList<CollectionComparison> Items, string? Failure) Split(CompareRead read) =>
        read switch
        {
            IReadOnlyList<CollectionComparison> items => (items, null),
            StepFailure failure => ([], failure.Detail),
        };

    private static (IReadOnlyList<OpLogEntry> Items, string? Failure) Split(EntriesRead read) =>
        read switch
        {
            IReadOnlyList<OpLogEntry> items => (items, null),
            StepFailure failure => ([], failure.Detail),
        };

    private static (HashSet<string> Items, string? Failure) Split(IdsRead read) =>
        read switch
        {
            HashSet<string> items => (items, null),
            StepFailure failure => (new HashSet<string>(StringComparer.Ordinal), failure.Detail),
        };

    private static (BackfillCursor? Cursor, string? Failure) Split(CursorRead read) =>
        read switch
        {
            BackfillCursor cursor => (cursor, null),
            StepFailure failure => (null, failure.Detail),
        };

    private static (ChangeFeedPage? Page, string? Failure) Split(FeedRead read) =>
        read switch
        {
            ChangeFeedPage page => (page, null),
            StepFailure failure => (null, failure.Detail),
        };

    private static (SnapshotRecord? Snapshot, string? Failure) Split(SnapshotRead read) =>
        read switch
        {
            SnapshotRecord snapshot => (snapshot, null),
            StepFailure failure => (null, failure.Detail),
        };

    private static (CollectionComparison? Comparison, string? Failure) Split(ComparisonRead read) =>
        read switch
        {
            CollectionComparison comparison => (comparison, null),
            StepFailure failure => (null, failure.Detail),
        };

    private static (DatabaseReplicationSummary? Summary, string? Failure) Split(SummaryRead read) =>
        read switch
        {
            DatabaseReplicationSummary summary => (summary, null),
            StepFailure failure => (null, failure.Detail),
        };

    private static (MigrationJournal? Journal, string? Failure) Split(CaptureRead read) =>
        read switch
        {
            Captured captured => (captured.Journal, null),
            StepFailure failure => (null, failure.Detail),
        };

    private static (long Value, string? Failure) Split(LongRead read) =>
        read switch
        {
            long value => (value, null),
            StepFailure failure => (0L, failure.Detail),
        };

    private static (long Applied, string? Failure) Split(ApplyRead read) =>
        read switch
        {
            Applied applied => (applied.Count, null),
            StepFailure failure => (0L, failure.Detail),
        };

    private static (long RestoreEpoch, string? Failure) Split(RestoreRead read) =>
        read switch
        {
            DatabaseRestored restored => (restored.RestoreEpoch, null),
            StepFailure failure => (0L, failure.Detail),
        };

    private static (long Value, string? Failure) Split(PeerCursorOutcome read) =>
        read switch
        {
            long value => (value, null),
            StorageFailure failure => (0L, failure.Detail),
        };
}
