using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private readonly record struct Inventory(IReadOnlyList<MigrationCheck> Checks, IReadOnlyList<CollectionReport> Collections, long LastSeq);

    private readonly union InventoryRead(Inventory, StepFailure);

    public async ValueTask<MigrationOutcome> PlanAsync(CancellationToken cancellationToken)
    {
        if (ValidateDirectories() is { } invalid)
        {
            return new MigrationFailed("plan", invalid);
        }

        if ((AcquireRunLock() ?? AcquireLayoutLease(exclusive: false)) is { } locked)
        {
            return new MigrationFailed("plan", locked);
        }

        if (File.Exists(JournalPath))
        {
            return new MigrationFailed("plan", $"A migration run already exists at '{_options.RunDirectory}'.");
        }

        var now = _time.GetUtcNow();
        var journal = new MigrationJournal(
            MigrationJournal.CurrentFormat,
            $"pm-{now:yyyyMMddTHHmmss}-{Guid.NewGuid():N}"[..36],
            _options.Node,
            _options.DataDirectory,
            now,
            MigrationPhase.Planned,
            [],
            [],
            0,
            null,
            null,
            null,
            []);
        var inventory = await InventoryAsync(Live, PlatformMigrationLayout.SystemDb, journal, cancellationToken);
        return inventory switch
        {
            Inventory current when current.Checks.All(static check => check.Passed)
                && current.Collections.All(static collection => collection.CrossStoreFields.All(static field => field.Orphans == 0))
                => Commit("plan", journal, $"Planned at source seq {current.LastSeq}.", current.Checks, current.Collections),
            Inventory current when current.Collections.Any(static collection => collection.CrossStoreFields.Any(static field => field.Orphans != 0))
                => Report("plan", journal, [.. current.Checks, Fail("orphans", "Some ownership references point to missing documents.")], current.Collections),
            Inventory current => Report("plan", journal, current.Checks, current.Collections),
            StepFailure failure => new MigrationFailed("plan", failure.Detail),
        };
    }

    public async ValueTask<MigrationOutcome> PreflightAsync(CancellationToken cancellationToken) =>
        await RunAsync(Open("preflight", static _ => null), async journal =>
            await InventoryAsync(Live, PlatformMigrationLayout.SystemDb, journal, cancellationToken) switch
            {
                Inventory current => Report("preflight", journal, current.Checks, current.Collections),
                StepFailure failure => new MigrationFailed("preflight", failure.Detail),
            });

    private async ValueTask<InventoryRead> InventoryAsync(DocumentEngine engine, string databaseKey, MigrationJournal journal, CancellationToken cancellationToken)
    {
        var checks = new List<MigrationCheck>
        {
            await IntegrityCheckAsync(engine, databaseKey, cancellationToken),
            await LegacyMarkerCheckAsync(engine, databaseKey, cancellationToken),
            await AuthHandleCheckAsync(engine, cancellationToken),
            FenceCheck(journal),
            await DeferredOpsCheckAsync(engine, databaseKey, cancellationToken),
            await BacklogCheckAsync(engine, cancellationToken),
        };
        var summary = await SummaryAsync(engine, databaseKey, cancellationToken);
        var (current, summaryFailure) = Split(summary);
        var lastSeq = current?.LastSeq ?? 0;
        checks.Add(current is null
            ? Fail("source_position", summaryFailure ?? databaseKey)
            : Pass(
                "source_position",
                $"last seq {current.LastSeq}, max hlc {current.MaxHlc}, restore epoch {current.RestoreEpoch}, peers "
                + string.Join(", ", current.PeerCursors.Select(static peer => $"{peer.PeerNode}@{peer.LastSeq}"))));
        if (await SourceEpochCheckAsync(engine, databaseKey, cancellationToken) is { } epochCheck)
        {
            checks.Add(epochCheck);
        }

        checks.Add(await CaptureCheckAsync(engine, databaseKey, lastSeq, cancellationToken));

        var listed = await ListCollectionsAsync(engine, databaseKey, cancellationToken);
        var (collections, listFailure) = Split(listed);
        if (listFailure is not null)
        {
            return new StepFailure(listFailure);
        }

        checks.Add(await ReservedDatabaseCheckAsync(engine, databaseKey, collections, cancellationToken));
        var references = PlatformMigrationLayout.SplitCrossStoreReferences(collections);
        var ownership = OwnershipReferences(collections, references);
        var idCache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var reports = new List<CollectionReport>();
        foreach (var collection in collections)
        {
            var counted = await CountAsync(engine, databaseKey, collection.Name, cancellationToken);
            var (documents, countFailure) = Split(counted);
            if (countFailure is not null)
            {
                return new StepFailure(countFailure);
            }

            var fields = new List<CrossStoreFieldReport>();
            foreach (var reference in ownership.Where(reference => string.Equals(reference.Collection, collection.Name, StringComparison.Ordinal)))
            {
                var orphans = await CountOrphansAsync(engine, databaseKey, reference, idCache, cancellationToken);
                var (count, orphanFailure) = Split(orphans);
                if (orphanFailure is not null)
                {
                    return new StepFailure(orphanFailure);
                }

                fields.Add(new CrossStoreFieldReport(
                    reference.Field,
                    reference.TargetCollection,
                    reference.TargetDb,
                    reference.OnDelete,
                    reference.OnDelete != OnDeleteAction.Restrict && !string.Equals(reference.SourceDb, reference.TargetDb, StringComparison.Ordinal),
                    count));
            }

            reports.Add(new CollectionReport(
                collection.Name,
                PlatformMigrationLayout.SplitStoreFor(collection.Name),
                documents,
                fields,
                PlatformMigrationLayout.DroppedRelations(collection)));
        }

        return new Inventory(checks, reports, lastSeq);
    }

    private static IReadOnlyList<CrossStoreReference> OwnershipReferences(
        IReadOnlyList<CollectionDefinition> collections,
        IReadOnlyList<CrossStoreReference> references)
    {
        var byName = collections.ToDictionary(static collection => collection.Name, StringComparer.Ordinal);
        var explicitRefs = PlatformMigrationLayout.OwnershipFields
            .Where(entry => byName.TryGetValue(entry.Collection, out var definition)
                && definition.Fields.Any(field => string.Equals(field.Name, entry.Field, StringComparison.Ordinal))
                && !references.Any(reference => string.Equals(reference.Collection, entry.Collection, StringComparison.Ordinal)
                    && string.Equals(reference.Field, entry.Field, StringComparison.Ordinal)))
            .Select(static entry => new CrossStoreReference(
                entry.Collection,
                entry.Field,
                PlatformMigrationLayout.SplitStoreFor(entry.Collection),
                entry.Target,
                PlatformMigrationLayout.SplitStoreFor(entry.Target),
                OnDeleteAction.Restrict));
        return [.. references, .. explicitRefs];
    }

    private async ValueTask<LongRead> CountOrphansAsync(
        DocumentEngine engine,
        string databaseKey,
        CrossStoreReference reference,
        Dictionary<string, HashSet<string>> idCache,
        CancellationToken cancellationToken)
    {
        return await OrphansAsync(engine, databaseKey, reference.Collection, reference.Field, engine, databaseKey, reference.TargetCollection, idCache, cancellationToken);
    }

    private async ValueTask<LongRead> OrphansAsync(
        DocumentEngine sourceEngine,
        string sourceDb,
        string collection,
        string field,
        DocumentEngine targetEngine,
        string targetDb,
        string targetCollection,
        Dictionary<string, HashSet<string>> idCache,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{targetDb}/{targetCollection}";
        if (!idCache.TryGetValue(cacheKey, out var ids))
        {
            var collected = await CollectIdsAsync(targetEngine, targetDb, targetCollection, cancellationToken);
            var (set, failure) = Split(collected);
            if (failure is not null)
            {
                return new StepFailure(failure);
            }

            ids = set;
            idCache[cacheKey] = ids;
        }

        var values = await CollectFieldValuesAsync(sourceEngine, sourceDb, collection, field, cancellationToken);
        return values switch
        {
            HashSet<string> referenced => (long)referenced.Count(value => !ids.Contains(value)),
            StepFailure f => f,
        };
    }

    private static async ValueTask<MigrationCheck> IntegrityCheckAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken) =>
        await engine.CheckIntegrityAsync(databaseKey, cancellationToken) switch
        {
            DatabaseIntegrityOk => Pass("integrity", $"{databaseKey} passed its integrity check."),
            DatabaseIntegrityMissing => Fail("integrity", $"{databaseKey} is missing."),
            DatabaseIntegrityCorrupt corrupt => Fail("integrity", $"{databaseKey} failed its integrity check: {corrupt.Detail}"),
            StorageFailure failure => Fail("integrity", failure.Detail),
        };

    private static async ValueTask<MigrationCheck> LegacyMarkerCheckAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken) =>
        await PlatformMigrationLayout.ReadLayoutAsync(engine, databaseKey, cancellationToken) switch
        {
            StoredDocument => Fail("legacy_layout", $"{databaseKey} already records a split layout."),
            CollectionNotFound => Pass("legacy_layout", $"{databaseKey} has no split layout record."),
            DocumentNotFound => Pass("legacy_layout", $"{databaseKey} has no split layout record."),
            EngineValidationFailure invalid => Fail("legacy_layout", invalid.Message),
            StorageFailure failure => Fail("legacy_layout", failure.Detail),
        };

    private static async ValueTask<MigrationCheck> AuthHandleCheckAsync(DocumentEngine engine, CancellationToken cancellationToken)
    {
        var state = await engine.CheckIntegrityAsync(PlatformMigrationLayout.AuthDb, cancellationToken);
        return state switch
        {
            DatabaseIntegrityMissing => Pass("reserved_auth_handle", $"{PlatformMigrationLayout.AuthDb} does not exist."),
            DatabaseIntegrityOk => await ListCollectionsAsync(engine, PlatformMigrationLayout.AuthDb, cancellationToken) switch
            {
                IReadOnlyList<CollectionDefinition> { Count: 0 } => Pass("reserved_auth_handle", $"{PlatformMigrationLayout.AuthDb} exists and is empty."),
                IReadOnlyList<CollectionDefinition> existing => Fail(
                    "reserved_auth_handle",
                    $"{PlatformMigrationLayout.AuthDb} already holds {existing.Count} collections; archive it before migrating."),
                StepFailure failure => Fail("reserved_auth_handle", failure.Detail),
            },
            DatabaseIntegrityCorrupt corrupt => Fail("reserved_auth_handle", corrupt.Detail),
            StorageFailure failure => Fail("reserved_auth_handle", failure.Detail),
        };
    }

    private MigrationCheck FenceCheck(MigrationJournal journal) =>
        FenceNotHeldByOtherRun(journal) switch
        {
            null => Pass("fence", DescribeFence(journal)),
            { } reason => Fail("fence", reason),
        };

    private static async ValueTask<MigrationCheck> DeferredOpsCheckAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken) =>
        await engine.ListDeferredOpsAsync(databaseKey, 20, cancellationToken) switch
        {
            IReadOnlyList<DeferredOpInfo> { Count: 0 } => Pass("pending_transactions", $"{databaseKey} has no deferred changes."),
            IReadOnlyList<DeferredOpInfo> deferred => Fail(
                "pending_transactions",
                $"{databaseKey} has deferred changes waiting on {string.Join(", ", deferred.Select(static op => $"{op.Collection}/{op.DocId}").Distinct(StringComparer.Ordinal))}; let replication settle first."),
            StorageFailure failure => Fail("pending_transactions", failure.Detail),
        };

    private static async ValueTask<MigrationCheck> BacklogCheckAsync(DocumentEngine engine, CancellationToken cancellationToken) =>
        await engine.GetReplicationBacklogAsync(cancellationToken) switch
        {
            ReplicationBacklog { Parked: 0, DeadLetters: 0, PendingDatabaseDeletes: 0 } backlog => Pass(
                "replication_backlog",
                $"parked {Count(backlog.Parked)}, dead letters {Count(backlog.DeadLetters)}, pending database deletes {Count(backlog.PendingDatabaseDeletes)}"),
            ReplicationBacklog backlog => Fail(
                "replication_backlog",
                $"parked {Count(backlog.Parked)}, dead letters {Count(backlog.DeadLetters)}, pending database deletes {Count(backlog.PendingDatabaseDeletes)}; "
                + "drain parked changes, resolve dead letters and finish database deletes first."),
            StorageFailure failure => Fail("replication_backlog", failure.Detail),
        };

    private async ValueTask<MigrationCheck?> SourceEpochCheckAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        if (_options.ExpectedSystemEpoch is not { } expected)
        {
            return null;
        }

        if (expected < 0 || expected > long.MaxValue - 2)
        {
            return Fail("source_epoch", $"The expected restore epoch {Count(expected)} is out of range.");
        }

        var (current, failure) = Split(await engine.GetRestoreEpochAsync(databaseKey, cancellationToken));
        return failure is not null
            ? Fail("source_epoch", $"{databaseKey}: {failure}")
            : current == expected
                ? Pass("source_epoch", $"{databaseKey} is at the expected restore epoch {Count(expected)}.")
                : Fail("source_epoch", $"{databaseKey} is at restore epoch {Count(current)}, not the expected {Count(expected)}.");
    }

    private async ValueTask<MigrationCheck> CaptureCheckAsync(DocumentEngine engine, string databaseKey, long lastSeq, CancellationToken cancellationToken) =>
        await ReadFeedAsync(engine, databaseKey, lastSeq, cancellationToken) switch
        {
            ChangeFeedPage page => Pass("change_capture", $"change log readable after seq {lastSeq} (compacted through {page.CompactedThrough})."),
            StepFailure failure => Fail("change_capture", failure.Detail),
        };

    private async ValueTask<MigrationCheck> ReservedDatabaseCheckAsync(
        DocumentEngine engine,
        string databaseKey,
        IReadOnlyList<CollectionDefinition> collections,
        CancellationToken cancellationToken)
    {
        if (!collections.Any(static collection => string.Equals(collection.Name, PlatformMigrationLayout.DatabasesCollection, StringComparison.Ordinal)))
        {
            return Pass("reserved_database_handles", "No database records exist.");
        }

        var collisions = new List<string>();
        var cursor = new DocumentCursor(engine, databaseKey, PlatformMigrationLayout.DatabasesCollection, _options.BatchSize);
        while (true)
        {
            var (document, failure) = Unpack(await cursor.NextAsync(cancellationToken));
            if (failure is not null)
            {
                return Fail("reserved_database_handles", failure);
            }

            if (document is null)
            {
                break;
            }

            var reservedId = document.Id is PlatformMigrationLayout.ReservedAuthDatabaseId or PlatformMigrationLayout.ReservedDashboardDatabaseId;
            var reservedName = string.Equals(ReadString(document, "project_id"), PlatformMigrationLayout.ReservedProjectId, StringComparison.Ordinal)
                && ReadString(document, "name") is PlatformMigrationLayout.ReservedAuthDatabaseName or PlatformMigrationLayout.ReservedDashboardDatabaseName;
            if (reservedId || reservedName)
            {
                collisions.Add(document.Id);
            }
        }

        return collisions.Count == 0
            ? Pass("reserved_database_handles", "No database record uses the reserved auth or dashboard handles.")
            : Fail("reserved_database_handles", $"Database records {string.Join(", ", collisions)} use reserved handles; rename or remove them first.");
    }

    private static string Count(long value) => value.ToString(CultureInfo.InvariantCulture);
}
