using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private readonly record struct MarkerFound(string Source);

    private readonly record struct MarkerAbsent;

    private readonly union MarkerRead(MarkerFound, MarkerAbsent, StepFailure);

    public async ValueTask<MigrationOutcome> CutoverAsync(CancellationToken cancellationToken) =>
        await RunAsync(
            Open("cutover", CutoverPrecondition),
            journal => CutoverCoreAsync(journal, cancellationToken));

    private string? CutoverPrecondition(MigrationJournal journal)
    {
        if (journal.Phase != MigrationPhase.Verified || journal.Verified is null)
        {
            return $"Cutover needs a passing verification; the run is {journal.Phase}.";
        }

        if (!journal.Verified.Fenced)
        {
            return "The last verification ran without the write fence; fence, stop the server and verify again.";
        }

        return journal.Cutover is not null
            ? "A cutover was already attempted; run rollback to return to the legacy layout."
            : FenceHeldByRun(journal);
    }

    private async ValueTask<MigrationOutcome> CutoverCoreAsync(MigrationJournal journal, CancellationToken cancellationToken)
    {
        if (await QuietWindowAsync(Live, [PlatformMigrationLayout.SystemDb], cancellationToken) is { } noisy)
        {
            return Report("cutover", journal, [Fail("quiet_window", noisy)]);
        }

        if (await SourceEpochCheckAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken) is { Passed: false } sourceEpoch)
        {
            return Report("cutover", journal, [sourceEpoch]);
        }

        var verifiedSeq = journal.Verified!.SourceSeq;
        var seq = await LastSeqAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        var moved = seq switch
        {
            long value when value == verifiedSeq => null,
            long value => $"The source moved from seq {Count(verifiedSeq)} to {Count(value)} after verification; run verify again.",
            StepFailure failure => failure.Detail,
        };
        if (moved is not null)
        {
            return Report("cutover", journal, [Fail("source_unchanged", moved)]);
        }

        var handle = await AuthHandleCheckAsync(Live, cancellationToken);
        if (!handle.Passed)
        {
            return Report("cutover", journal, [handle]);
        }

        foreach (var databaseKey in (string[])[PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.SystemDb])
        {
            if (await WriteMarkerAsync(Staging, databaseKey, cancellationToken) is { } markerFailure)
            {
                return new MigrationFailed("cutover", markerFailure);
            }
        }

        var exports = new List<SnapshotRecord>();
        foreach (var (engine, databaseKey, label) in ((DocumentEngine, string, string)[])[
            (Live, PlatformMigrationLayout.SystemDb, "legacy-base"),
            (Staging, PlatformMigrationLayout.AuthDb, "staged-auth"),
            (Staging, PlatformMigrationLayout.SystemDb, "staged-system")])
        {
            var exported = await ExportVersionedAsync(engine, databaseKey, label, 1, cancellationToken);
            var (record, failure) = Split(exported);
            if (record is null)
            {
                return new MigrationFailed("cutover", failure ?? label);
            }

            exports.Add(record);
        }

        var epoch = await Live.GetRestoreEpochAsync(PlatformMigrationLayout.SystemDb, cancellationToken);
        var (currentEpoch, epochFailure) = Split(epoch);
        if (epochFailure is not null)
        {
            return new MigrationFailed("cutover", epochFailure);
        }

        if (CutoverEpochProblem(currentEpoch, exports[0], exports[2]) is { } epochProblem)
        {
            return Report("cutover", journal, [Fail("source_epoch", epochProblem)]);
        }

        var pending = journal with { Cutover = new CutoverRecord(exports[0], exports[1], exports[2], 0, 0, currentEpoch + 1, _time.GetUtcNow()) };
        if (SaveJournal(pending.Record(_time.GetUtcNow(), "cutover", "Cutover started; the legacy base snapshot is recorded.")) is { } saveFailure)
        {
            return new MigrationFailed("cutover", $"The journal could not be saved: {saveFailure}");
        }

        if (await InstallAuthAsync(exports[1], cancellationToken) is { } installFailure)
        {
            return new MigrationFailed("cutover", $"{installFailure}; the system database is unchanged, run rollback to clean up.");
        }

        var created = await Live.CreateEmptyDatabaseAsync(PlatformMigrationLayout.DashboardDb, cancellationToken);
        var dashboardFailure = created switch
        {
            DbCreatedEmpty => null,
            DbAlreadyLocal => null,
            StorageFailure failure => failure.Detail,
        };
        if (dashboardFailure is not null)
        {
            return new MigrationFailed("cutover", dashboardFailure);
        }

        var restored = await RestoreSnapshotAsync(Live, PlatformMigrationLayout.SystemDb, exports[2], currentEpoch + 1, cancellationToken);
        var (restoreEpoch, restoreFailure) = Split(restored);
        if (restoreFailure is not null)
        {
            return new MigrationFailed("cutover", $"{restoreFailure}; run rollback to return to the legacy layout.");
        }

        var authSeq = await LastSeqAsync(Live, PlatformMigrationLayout.AuthDb, cancellationToken);
        var systemSeq = await LastSeqAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (authBaseline, authFailure) = Split(authSeq);
        var (systemBaseline, systemFailure) = Split(systemSeq);
        var baselineFailure = authFailure ?? systemFailure;
        var done = pending with
        {
            Phase = MigrationPhase.CutOver,
            Cutover = pending.Cutover! with
            {
                AuthBaselineSeq = authBaseline,
                SystemBaselineSeq = systemBaseline,
                SystemRestoreEpoch = restoreEpoch,
            },
        };
        var checks = new List<MigrationCheck>
        {
            baselineFailure is null
                ? Pass("baselines", $"{PlatformMigrationLayout.AuthDb} seq {Count(authBaseline)}, {PlatformMigrationLayout.SystemDb} seq {Count(systemBaseline)}, epoch {Count(restoreEpoch)}")
                : Fail("baselines", baselineFailure),
        };
        if (_options.ExpectedSystemEpoch is { } expectedEpoch)
        {
            checks.Add(restoreEpoch == expectedEpoch + 1
                ? Pass("system_epoch", $"{PlatformMigrationLayout.SystemDb} moved from restore epoch {Count(expectedEpoch)} to {Count(restoreEpoch)}")
                : Fail("system_epoch", $"{PlatformMigrationLayout.SystemDb} is at restore epoch {Count(restoreEpoch)}, not {Count(expectedEpoch + 1)}; run rollback"));
        }

        checks.AddRange(await SplitLayoutChecksAsync(Live, cancellationToken));
        var comparisons = new List<CollectionComparison>();
        foreach (var databaseKey in (string[])[PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.SystemDb])
        {
            var compared = await CompareDatabaseAsync(Staging, Live, databaseKey, cancellationToken);
            var (items, compareFailure) = Split(compared);
            comparisons.AddRange(items);
            if (compareFailure is not null)
            {
                checks.Add(Fail($"installed:{databaseKey}", compareFailure));
            }
        }

        checks.Add(Pass("next", $"release the fence and start the server with {PlatformSplitVariable}=true, or run rollback"));
        return Commit("cutover", done, "Cutover installed the split layout.", checks, comparisons: comparisons);
    }

    private string? CutoverEpochProblem(long currentEpoch, SnapshotRecord legacyBase, SnapshotRecord stagedSystem)
    {
        if (_options.ExpectedSystemEpoch is not { } expected)
        {
            return null;
        }

        if (currentEpoch != expected || legacyBase.RestoreEpoch != expected)
        {
            return $"{PlatformMigrationLayout.SystemDb} is at restore epoch {Count(currentEpoch)} (legacy base snapshot {Count(legacyBase.RestoreEpoch)}), not the expected {Count(expected)}.";
        }

        return stagedSystem.RestoreEpoch > expected
            ? $"The staged system snapshot is at restore epoch {Count(stagedSystem.RestoreEpoch)}, so installing it would skip past epoch {Count(expected + 1)}."
            : null;
    }

    public async ValueTask<MigrationOutcome> LayoutAsync(CancellationToken cancellationToken)
    {
        if (ValidateDirectories() is { } invalid)
        {
            return new MigrationFailed("layout", invalid);
        }

        if (AcquireLayoutLease(exclusive: false) is { } busy)
        {
            return new MigrationFailed("layout", busy);
        }

        IReadOnlyList<MigrationCheck> checks = await ReadMarkerAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken) switch
        {
            MarkerAbsent => [Pass("layout", $"legacy: {PlatformSplitVariable}=false can start; the system database has no split record")],
            MarkerFound found => [Pass("layout", $"split ({found.Source}): {PlatformSplitVariable}=true can start when the split checks pass"), .. await SplitLayoutChecksAsync(Live, cancellationToken)],
            StepFailure failure => [Fail("layout", failure.Detail)],
        };
        return new MigrationReport("layout", string.Empty, MigrationPhase.Planned, checks, [], []);
    }

    private static async ValueTask<IReadOnlyList<MigrationCheck>> SplitLayoutChecksAsync(DocumentEngine engine, CancellationToken cancellationToken)
    {
        var system = await ReadMarkerAsync(engine, PlatformMigrationLayout.SystemDb, cancellationToken);
        var auth = await engine.CheckIntegrityAsync(PlatformMigrationLayout.AuthDb, cancellationToken) switch
        {
            DatabaseIntegrityOk => await ReadMarkerAsync(engine, PlatformMigrationLayout.AuthDb, cancellationToken),
            DatabaseIntegrityMissing => new StepFailure("the auth database is missing"),
            DatabaseIntegrityCorrupt corrupt => new StepFailure(corrupt.Detail),
            StorageFailure failure => new StepFailure(failure.Detail),
        };
        var systemSource = system switch
        {
            MarkerFound found => (found.Source, (string?)null),
            MarkerAbsent => (null, "the system database has no split record"),
            StepFailure failure => (null, failure.Detail),
        };
        var authSource = auth switch
        {
            MarkerFound found => (found.Source, (string?)null),
            MarkerAbsent => (null, "the auth database has no split record"),
            StepFailure failure => (null, failure.Detail),
        };
        var markers = (systemSource.Item2 ?? authSource.Item2) is { } markerProblem
            ? Fail("split_markers", markerProblem)
            : string.Equals(systemSource.Item1, authSource.Item1, StringComparison.Ordinal)
                ? Pass("split_markers", $"both databases record the {systemSource.Item1} split layout")
                : Fail("split_markers", "the system and auth layout records do not match");
        var listed = await ListCollectionsAsync(engine, PlatformMigrationLayout.SystemDb, cancellationToken);
        var references = listed switch
        {
            IReadOnlyList<CollectionDefinition> collections => PlatformMigrationLayout.CrossStoreRefFields(collections) switch
            {
                { Count: 0 } => Pass("split_references", "no system collection references an auth collection"),
                { } fields => Fail("split_references", $"still referencing auth collections: {string.Join(", ", fields)}"),
            },
            StepFailure failure => Fail("split_references", failure.Detail),
        };
        var leftovers = listed switch
        {
            IReadOnlyList<CollectionDefinition> collections => collections.Where(static collection => PlatformMigrationLayout.AuthCollections.Contains(collection.Name)).ToArray() switch
            {
                { Length: 0 } => Pass("split_separation", "the system database holds no auth collections"),
                { } found => Fail("split_separation", $"auth collections remain in the system database: {string.Join(", ", found.Select(static collection => collection.Name))}"),
            },
            StepFailure failure => Fail("split_separation", failure.Detail),
        };
        return [markers, references, leftovers];
    }

    private static async ValueTask<MarkerRead> ReadMarkerAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken) =>
        await PlatformMigrationLayout.ReadLayoutAsync(engine, databaseKey, cancellationToken) switch
        {
            StoredDocument document when string.Equals(ReadString(document, PlatformMigrationLayout.LayoutField), PlatformMigrationLayout.SplitLayoutName, StringComparison.Ordinal)
                && ReadString(document, PlatformMigrationLayout.SourceField) is { } source
                && PlatformMigrationLayout.IsRecognizedSource(source) => new MarkerFound(source),
            StoredDocument => new StepFailure($"the layout record in {databaseKey} is not recognized"),
            CollectionNotFound => new MarkerAbsent(),
            DocumentNotFound => new MarkerAbsent(),
            EngineValidationFailure invalid => new StepFailure(invalid.Message),
            StorageFailure failure => new StepFailure(failure.Detail),
        };

    private async ValueTask<string?> WriteMarkerAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(databaseKey, PlatformMigrationLayout.LayoutDefinition(), cancellationToken);
        var schemaFailure = created switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure invalid => invalid.Message,
            StorageFailure failure => failure.Detail,
        };
        if (schemaFailure is not null)
        {
            return $"{databaseKey}: {schemaFailure}";
        }

        var payload = PlatformMigrationLayout.MarkerPayload(PlatformMigrationLayout.MigrationSource, _time.GetUtcNow());
        var written = await engine.UpsertDocumentAsync(databaseKey, PlatformMigrationLayout.LayoutCollection, PlatformMigrationLayout.LayoutDocumentId, payload, cancellationToken);
        return written switch
        {
            StoredDocument => null,
            CollectionNotFound missing => $"{databaseKey}: {missing.Name} is missing",
            DocumentNotFound missing => $"{databaseKey}: {missing.Id} is missing",
            EngineValidationFailure invalid => $"{databaseKey}: {invalid.Message}",
            UniqueConstraintFailure unique => $"{databaseKey}: {unique.Detail}",
            ForeignKeyFailure foreignKey => $"{databaseKey}: {foreignKey.Detail}",
            StorageFailure failure => $"{databaseKey}: {failure.Detail}",
        };
    }

    private async ValueTask<string?> InstallAuthAsync(SnapshotRecord stagedAuth, CancellationToken cancellationToken)
    {
        if (VerifySnapshotFile(stagedAuth) is { } invalid)
        {
            return invalid;
        }

        var working = Path.Combine(_options.RunDirectory, $".import-{Guid.NewGuid():N}.tmp");
        if (PlatformMigrationFiles.CopyDurable(SnapshotPath(stagedAuth), working) is { } copyFailure)
        {
            return copyFailure;
        }

        var imported = await Live.ImportSnapshotAsync(PlatformMigrationLayout.AuthDb, working, cancellationToken: cancellationToken);
        DeleteQuietly(working);
        return imported switch
        {
            SnapshotImported => null,
            SnapshotImportRejected rejected => $"{rejected.DatabaseKey} already holds changes through seq {Count(rejected.LocalLastSeq)}",
            StorageFailure failure => failure.Detail,
        };
    }

    private async ValueTask<CompareRead> CompareDatabaseAsync(DocumentEngine source, DocumentEngine target, string databaseKey, CancellationToken cancellationToken)
    {
        var listed = await ListCollectionsAsync(source, databaseKey, cancellationToken);
        var (collections, failure) = Split(listed);
        if (failure is not null)
        {
            return new StepFailure(failure);
        }

        var comparisons = new List<CollectionComparison>();
        foreach (var collection in collections)
        {
            var compared = await CompareCollectionAsync(source, databaseKey, target, databaseKey, collection.Name, cancellationToken);
            var (comparison, compareFailure) = Split(compared);
            if (comparison is null)
            {
                return new StepFailure(compareFailure ?? collection.Name);
            }

            comparisons.Add(comparison);
        }

        return comparisons;
    }
}
