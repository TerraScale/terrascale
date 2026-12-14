using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private readonly union EntriesRead(IReadOnlyList<OpLogEntry>, StepFailure);

    public async ValueTask<MigrationOutcome> RollbackAsync(CancellationToken cancellationToken) =>
        await RunAsync(
            Open("rollback", journal => journal.Cutover is null || journal.Phase == MigrationPhase.RolledBack
                ? $"Rollback needs a cutover to undo; the run is {journal.Phase}."
                : FenceHeldByRun(journal)),
            journal => RollbackCoreAsync(journal, journal.Cutover!, cancellationToken));

    private async ValueTask<MigrationOutcome> RollbackCoreAsync(MigrationJournal journal, CutoverRecord cutover, CancellationToken cancellationToken)
    {
        if (RollbackEpochProblem(cutover) is { } recorded)
        {
            return Report("rollback", journal, [Fail("system_epoch", recorded)]);
        }

        if (await RunningEpochCheckAsync(cutover, cancellationToken) is { Passed: false } running)
        {
            return Report("rollback", journal, [running]);
        }

        var authPresent = await IsPresentAsync(PlatformMigrationLayout.AuthDb, cancellationToken);
        var dashboardPresent = await IsPresentAsync(PlatformMigrationLayout.DashboardDb, cancellationToken);
        string[] quietStores =
        [
            .. authPresent ? [PlatformMigrationLayout.AuthDb] : Array.Empty<string>(),
            PlatformMigrationLayout.SystemDb,
            .. dashboardPresent ? [PlatformMigrationLayout.DashboardDb] : Array.Empty<string>(),
        ];
        if (await QuietWindowAsync(Live, quietStores, cancellationToken) is { } noisy)
        {
            return Report("rollback", journal, [Fail("quiet_window", noisy)]);
        }

        var archives = new Dictionary<string, SnapshotRecord>(StringComparer.Ordinal);
        foreach (var databaseKey in quietStores)
        {
            var exported = await ExportVersionedAsync(Live, databaseKey, $"split-archive{databaseKey}", 1, cancellationToken);
            var (record, failure) = Split(exported);
            if (record is null)
            {
                return new MigrationFailed("rollback", failure ?? databaseKey);
            }

            archives[databaseKey] = record;
        }

        if (_rollbackEngine is not null)
        {
            await _rollbackEngine.DisposeAsync();
            _rollbackEngine = null;
        }

        if (ResetDirectory(Path.Combine(_options.RunDirectory, RollbackDirectory)) is { } reset)
        {
            return new MigrationFailed("rollback", reset);
        }

        var based = await RestoreSnapshotAsync(RollbackStage, PlatformMigrationLayout.SystemDb, cutover.LegacyBase, 0, cancellationToken);
        var baseFailure = based switch
        {
            DatabaseRestored => null,
            StepFailure failure => failure.Detail,
        };
        if (baseFailure is not null)
        {
            return new MigrationFailed("rollback", baseFailure);
        }

        var systemIsSplit = await ReadMarkerAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken) switch
        {
            MarkerFound => true,
            MarkerAbsent => false,
            StepFailure => true,
        };
        string[] splitStores =
        [
            .. authPresent ? [PlatformMigrationLayout.AuthDb] : Array.Empty<string>(),
            .. systemIsSplit ? [PlatformMigrationLayout.SystemDb] : Array.Empty<string>(),
        ];
        var schema = await ReconcileLegacySchemaAsync(splitStores, cancellationToken);
        if (!schema.Passed)
        {
            return Report("rollback", journal, [schema]);
        }

        var feeds = new List<OpLogEntry>();
        var through = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [PlatformMigrationLayout.AuthDb] = cutover.AuthBaselineSeq,
            [PlatformMigrationLayout.SystemDb] = cutover.SystemBaselineSeq,
        };
        foreach (var databaseKey in splitStores)
        {
            var read = await ReadAllChangesAsync(Live, databaseKey, through[databaseKey], cancellationToken);
            var (entries, failure) = Split(read);
            if (failure is not null)
            {
                return new MigrationFailed("rollback", failure);
            }

            through[databaseKey] = entries.Count == 0 ? through[databaseKey] : entries[^1].Seq;
            feeds.AddRange(entries.Where(static entry => !string.Equals(entry.Collection, PlatformMigrationLayout.LayoutCollection, StringComparison.Ordinal)));
        }

        var ordered = feeds
            .OrderBy(static entry => entry.Hlc)
            .ThenBy(static entry => entry.OriginNode, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Seq)
            .ToArray();
        var replayed = await ReplayIntoLegacyAsync(ordered, cancellationToken);
        var (counted, replayFailure) = replayed switch
        {
            Replayed tally => (tally, (string?)null),
            StepFailure failure => (default(Replayed), failure.Detail),
        };
        if (replayFailure is not null)
        {
            return new MigrationFailed("rollback", $"Replaying post-cutover changes failed: {replayFailure}");
        }

        var checks = new List<MigrationCheck>
        {
            schema,
            Pass("replay", $"replayed {Count(ordered.Length)} post-cutover changes into the legacy layout: {Count(counted.Applied)} applied, "
                + $"{Count(counted.Duplicate)} already present, {Count(counted.Superseded)} superseded, {Count(counted.Waiting)} waiting on references"),
            await SettleDeferredAsync(RollbackStage, PlatformMigrationLayout.SystemDb, cancellationToken),
        };
        var comparisons = new List<CollectionComparison>();
        checks.AddRange(await CompareRollbackAsync(authPresent, systemIsSplit, comparisons, cancellationToken));
        checks.Add(await DeletedAccountsCheckAsync(systemIsSplit, comparisons, cancellationToken));
        if (!checks.All(static check => check.Passed) || !comparisons.All(static comparison => comparison.Matches))
        {
            return Report("rollback", journal, checks, comparisons: comparisons);
        }

        checks.Add(await RemoveSplitOnlyHandlesAsync(archives.GetValueOrDefault(PlatformMigrationLayout.SystemDb), cancellationToken));
        checks.Add(await KeptDashboardCheckAsync(dashboardPresent, archives.GetValueOrDefault(PlatformMigrationLayout.DashboardDb), cancellationToken));
        if (!checks.All(static check => check.Passed))
        {
            return Report("rollback", journal, checks, comparisons: comparisons);
        }

        var exportedLegacy = await ExportVersionedAsync(RollbackStage, PlatformMigrationLayout.SystemDb, "rollback-system", 1, cancellationToken);
        var (legacy, legacyFailure) = Split(exportedLegacy);
        if (legacy is null)
        {
            return new MigrationFailed("rollback", legacyFailure ?? "The rollback snapshot could not be taken.");
        }

        if (await RunningEpochCheckAsync(cutover, cancellationToken) is { Passed: false } beforeRestore)
        {
            return Report("rollback", journal, [.. checks, beforeRestore], comparisons: comparisons);
        }

        var targetEpoch = cutover.SystemRestoreEpoch + 1;
        if (legacy.RestoreEpoch >= targetEpoch)
        {
            return Report("rollback", journal, [.. checks, Fail("system_epoch",
                $"the rollback snapshot is at restore epoch {Count(legacy.RestoreEpoch)}, so installing it would skip past epoch {Count(targetEpoch)}")], comparisons: comparisons);
        }

        var restored = await RestoreSnapshotAsync(Live, PlatformMigrationLayout.SystemDb, legacy, targetEpoch, cancellationToken);
        var (restoreEpoch, restoreFailure) = Split(restored);
        if (restoreFailure is not null)
        {
            return new MigrationFailed("rollback", restoreFailure);
        }

        checks.Add(restoreEpoch == targetEpoch
            ? Pass("system_epoch", $"{PlatformMigrationLayout.SystemDb} restored at epoch {Count(restoreEpoch)}")
            : Fail("system_epoch", $"{PlatformMigrationLayout.SystemDb} restored at epoch {Count(restoreEpoch)}, not {Count(targetEpoch)}"));

        var installed = await CompareDatabaseAsync(RollbackStage, Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (installedComparisons, installedFailure) = Split(installed);
        checks.Add(installedFailure is null ? Pass("installed", "the legacy system database matches the replayed rollback copy") : Fail("installed", installedFailure));
        checks.Add(await ReadMarkerAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken) switch
        {
            MarkerAbsent => Pass("legacy_start", $"{PlatformSplitVariable}=false can start"),
            MarkerFound found => Fail("legacy_start", $"the system database still records a {found.Source} split layout"),
            StepFailure failure => Fail("legacy_start", failure.Detail),
        });
        checks.Add(Pass("kept", authPresent
            ? $"{PlatformMigrationLayout.AuthDb} is kept untouched; archive it before another migration"
            : $"{PlatformMigrationLayout.AuthDb} was never installed"));
        var done = journal with
        {
            Phase = MigrationPhase.RolledBack,
            Rollback = new RollbackRecord(
                archives.GetValueOrDefault(PlatformMigrationLayout.AuthDb) ?? cutover.StagedAuth,
                archives[PlatformMigrationLayout.SystemDb],
                through[PlatformMigrationLayout.AuthDb],
                through[PlatformMigrationLayout.SystemDb],
                ordered.Length,
                restoreEpoch,
                _time.GetUtcNow(),
                archives.GetValueOrDefault(PlatformMigrationLayout.DashboardDb)),
        };
        var archived = string.Join(", ", archives.Values.Select(static archive => archive.File));
        return Commit("rollback", done, $"Rolled back to the legacy layout with post-cutover changes replayed; split stores archived as {archived}.", checks, comparisons: [.. comparisons, .. installedComparisons]);
    }

    private string? RollbackEpochProblem(CutoverRecord cutover)
    {
        var legacyEpoch = cutover.LegacyBase.RestoreEpoch;
        if (_options.ExpectedSystemEpoch is { } expected)
        {
            if (expected < 0 || expected > long.MaxValue - 2)
            {
                return $"The expected restore epoch {Count(expected)} is out of range.";
            }

            if (legacyEpoch != expected)
            {
                return $"The cutover recorded legacy restore epoch {Count(legacyEpoch)}, not the expected {Count(expected)}.";
            }

            if (cutover.SystemRestoreEpoch != expected + 1)
            {
                return $"The cutover recorded system restore epoch {Count(cutover.SystemRestoreEpoch)}, not {Count(expected + 1)}.";
            }

            return null;
        }

        return cutover.SystemRestoreEpoch <= legacyEpoch || cutover.SystemRestoreEpoch > long.MaxValue - 1
            ? $"The cutover recorded system restore epoch {Count(cutover.SystemRestoreEpoch)}, which does not follow legacy epoch {Count(legacyEpoch)}."
            : null;
    }

    private async ValueTask<MigrationCheck> RunningEpochCheckAsync(CutoverRecord cutover, CancellationToken cancellationToken)
    {
        var legacyEpoch = cutover.LegacyBase.RestoreEpoch;
        var (current, failure) = Split(await Live.GetRestoreEpochAsync(PlatformMigrationLayout.SystemDb, cancellationToken));
        if (failure is not null)
        {
            return Fail("running_epoch", $"{PlatformMigrationLayout.SystemDb}: {failure}");
        }

        return current == legacyEpoch || current == cutover.SystemRestoreEpoch
            ? Pass("running_epoch", $"{PlatformMigrationLayout.SystemDb} is at restore epoch {Count(current)} ({(current == legacyEpoch ? "legacy" : "split")})")
            : Fail("running_epoch", $"{PlatformMigrationLayout.SystemDb} is at restore epoch {Count(current)}, neither legacy {Count(legacyEpoch)} nor split {Count(cutover.SystemRestoreEpoch)}.");
    }

    private async ValueTask<bool> IsPresentAsync(string databaseKey, CancellationToken cancellationToken) =>
        await Live.CheckIntegrityAsync(databaseKey, cancellationToken) switch
        {
            DatabaseIntegrityOk => true,
            DatabaseIntegrityMissing => false,
            DatabaseIntegrityCorrupt => true,
            StorageFailure => true,
        };

    private async ValueTask<IReadOnlyList<MigrationCheck>> CompareRollbackAsync(
        bool authPresent,
        bool systemIsSplit,
        List<CollectionComparison> comparisons,
        CancellationToken cancellationToken)
    {
        var listed = await ListCollectionsAsync(RollbackStage, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (legacy, failure) = Split(listed);
        if (failure is not null)
        {
            return [Fail("rollback_matches_split", failure)];
        }

        var stores = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var databaseKey in (string[])[PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.SystemDb])
        {
            if ((databaseKey == PlatformMigrationLayout.AuthDb && !authPresent) || (databaseKey == PlatformMigrationLayout.SystemDb && !systemIsSplit))
            {
                continue;
            }

            var (collections, splitFailure) = Split(await ListCollectionsAsync(Live, databaseKey, cancellationToken));
            if (splitFailure is not null)
            {
                return [Fail("rollback_matches_split", splitFailure)];
            }

            foreach (var collection in collections)
            {
                stores[collection.Name] = databaseKey;
            }
        }

        foreach (var collection in legacy)
        {
            var store = stores.GetValueOrDefault(collection.Name) ?? PlatformMigrationLayout.SplitStoreFor(collection.Name);
            var sourceIsSplit = string.Equals(store, PlatformMigrationLayout.AuthDb, StringComparison.Ordinal) ? authPresent : systemIsSplit;
            var sourceDb = sourceIsSplit ? store : PlatformMigrationLayout.SystemDb;
            var compared = await CompareCollectionAsync(Live, sourceDb, RollbackStage, PlatformMigrationLayout.SystemDb, collection.Name, cancellationToken);
            var (comparison, compareFailure) = Split(compared);
            if (comparison is null)
            {
                return [Fail("rollback_matches_split", compareFailure ?? collection.Name)];
            }

            comparisons.Add(comparison);
        }

        return
        [
            comparisons.All(static comparison => comparison.Matches)
                ? Pass("rollback_matches_split", $"{Count(comparisons.Count)} collections match the live split stores document by document")
                : Fail("rollback_matches_split", "the replayed legacy copy differs from the live split stores"),
        ];
    }

    private async ValueTask<EntriesRead> ReadAllChangesAsync(DocumentEngine engine, string databaseKey, long afterSeq, CancellationToken cancellationToken)
    {
        var entries = new List<OpLogEntry>();
        var position = afterSeq;
        while (true)
        {
            var feed = await ReadFeedAsync(engine, databaseKey, position, cancellationToken);
            var (page, failure) = Split(feed);
            if (page is null)
            {
                return new StepFailure(failure ?? databaseKey);
            }

            if (page.Entries.Count == 0)
            {
                return entries;
            }

            entries.AddRange(page.Entries);
            position = page.Entries[^1].Seq;
        }
    }
}
