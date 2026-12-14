using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    public const int SnapshotFormat = 1;

    private readonly union SnapshotRead(SnapshotRecord, StepFailure);

    private readonly union RestoreRead(DatabaseRestored, StepFailure);

    public async ValueTask<MigrationOutcome> SnapshotAsync(CancellationToken cancellationToken) =>
        await RunAsync(
            Open("snapshot", static journal =>
                journal.Phase is MigrationPhase.Planned or MigrationPhase.Snapshotted && journal.Backfill.Count == 0
                    ? null
                    : "A snapshot can only be retaken before the backfill starts; plan a new run instead."),
            journal => SnapshotCoreAsync(journal, cancellationToken));

    private async ValueTask<MigrationOutcome> SnapshotCoreAsync(MigrationJournal journal, CancellationToken cancellationToken)
    {
        var version = journal.Snapshots.Count + 1;
        var exported = await ExportVersionedAsync(Live, PlatformMigrationLayout.SystemDb, $"system-v{version}", version, cancellationToken);
        var (snapshot, exportFailure) = Split(exported);
        if (snapshot is null)
        {
            return new MigrationFailed("snapshot", exportFailure ?? "The snapshot could not be taken.");
        }

        if (_rehearsal is not null)
        {
            await _rehearsal.DisposeAsync();
            _rehearsal = null;
        }

        if (ResetDirectory(Path.Combine(_options.RunDirectory, RehearsalDirectory)) is { } reset)
        {
            return new MigrationFailed("snapshot", reset);
        }

        var restored = await RestoreSnapshotAsync(Rehearsal, PlatformMigrationLayout.SystemDb, snapshot, 0, cancellationToken);
        var checks = new List<MigrationCheck>
        {
            Pass("snapshot", $"{snapshot.File} sha256 {snapshot.Sha256} at seq {snapshot.LastSeq}"),
            restored switch
            {
                DatabaseRestored done => Pass("restore_rehearsal", $"restored into the rehearsal store at epoch {done.RestoreEpoch}, last seq {done.LastSeq}"),
                StepFailure failure => Fail("restore_rehearsal", failure.Detail),
            },
            await IntegrityCheckAsync(Rehearsal, PlatformMigrationLayout.SystemDb, cancellationToken),
        };
        var comparisons = new List<CollectionComparison>();
        var liveSeq = await LastSeqAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (currentSeq, seqFailure) = Split(liveSeq);
        if (seqFailure is not null)
        {
            checks.Add(Fail("restore_matches_source", seqFailure));
        }
        else if (currentSeq != snapshot.LastSeq)
        {
            checks.Add(Pass("restore_matches_source", $"the source moved to seq {currentSeq}; changes after seq {snapshot.LastSeq} are captured by catchup"));
        }
        else if (checks.All(static check => check.Passed))
        {
            var compared = await CompareStoresAsync(Live, Rehearsal, static _ => PlatformMigrationLayout.SystemDb, cancellationToken);
            var (items, compareFailure) = Split(compared);
            comparisons.AddRange(items);
            checks.Add(compareFailure is null
                ? Pass("restore_matches_source", $"{items.Count} collections compared document by document")
                : Fail("restore_matches_source", compareFailure));
        }

        if (!checks.All(static check => check.Passed) || !comparisons.All(static comparison => comparison.Matches))
        {
            return Report("snapshot", journal, checks, comparisons: comparisons);
        }

        var next = journal with
        {
            Phase = MigrationPhase.Snapshotted,
            Snapshots = [.. journal.Snapshots, snapshot],
            CaptureSeq = snapshot.LastSeq,
        };
        return Commit("snapshot", next, $"Snapshot v{version} at seq {snapshot.LastSeq}, restore rehearsed.", checks, comparisons: comparisons);
    }

    private readonly union CompareRead(IReadOnlyList<CollectionComparison>, StepFailure);

    private async ValueTask<CompareRead> CompareStoresAsync(
        DocumentEngine source,
        DocumentEngine target,
        Func<string, string> targetDbFor,
        CancellationToken cancellationToken)
    {
        var listed = await ListCollectionsAsync(source, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (collections, failure) = Split(listed);
        if (failure is not null)
        {
            return new StepFailure(failure);
        }

        var comparisons = new List<CollectionComparison>();
        foreach (var collection in collections)
        {
            var compared = await CompareCollectionAsync(
                source,
                PlatformMigrationLayout.SystemDb,
                target,
                targetDbFor(collection.Name),
                collection.Name,
                cancellationToken);
            var (comparison, compareFailure) = Split(compared);
            if (comparison is null)
            {
                return new StepFailure(compareFailure ?? collection.Name);
            }

            comparisons.Add(comparison);
        }

        return comparisons;
    }

    private async ValueTask<SnapshotRead> ExportVersionedAsync(
        DocumentEngine engine,
        string databaseKey,
        string label,
        int version,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(_options.RunDirectory, SnapshotsDirectory);
        var stamp = _time.GetUtcNow();
        var partial = Path.Combine(directory, $"{label}-{stamp:yyyyMMddTHHmmssfff}.partial");
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (IOException ex)
        {
            return new StepFailure(ex.Message);
        }

        var exported = await engine.ExportSnapshotAsync(databaseKey, partial, durable: true, cancellationToken);
        return exported switch
        {
            SnapshotExported done => FinishSnapshot(databaseKey, label, version, stamp, partial, done),
            SnapshotNotFound missing => new StepFailure($"{missing.DatabaseKey} is not stored locally."),
            StorageFailure failure => new StepFailure($"{databaseKey}: {failure.Detail}"),
        };
    }

    private SnapshotRead FinishSnapshot(string databaseKey, string label, int version, DateTimeOffset stamp, string partial, SnapshotExported exported)
    {
        var name = $"{label}-{stamp:yyyyMMddTHHmmssfff}-seq{exported.LastSeq.ToString(CultureInfo.InvariantCulture)}.snapshot";
        var final = Path.Combine(_options.RunDirectory, SnapshotsDirectory, name);
        try
        {
            File.Move(partial, final, overwrite: false);
        }
        catch (IOException ex)
        {
            return new StepFailure(ex.Message);
        }

        if (PlatformMigrationFiles.Sha256(final) is not { } sha)
        {
            return new StepFailure($"The snapshot '{final}' could not be hashed.");
        }

        var record = new SnapshotRecord(
            version,
            SnapshotFormat,
            databaseKey,
            Path.Combine(SnapshotsDirectory, name),
            sha,
            new FileInfo(final).Length,
            exported.LastSeq,
            exported.MaxHlc,
            exported.RestoreEpoch,
            stamp);
        return PlatformMigrationFiles.WriteDurable($"{final}.manifest.json", JsonSerializer.SerializeToUtf8Bytes(record, ServerJson.Options)) switch
        {
            null => record,
            { } failure => new StepFailure(failure),
        };
    }

    private string SnapshotPath(SnapshotRecord snapshot) => Path.Combine(_options.RunDirectory, snapshot.File);

    private string? VerifySnapshotFile(SnapshotRecord snapshot) =>
        PlatformMigrationFiles.Sha256(SnapshotPath(snapshot)) switch
        {
            { } sha when string.Equals(sha, snapshot.Sha256, StringComparison.Ordinal) => null,
            { } => $"The snapshot '{snapshot.File}' does not match its recorded checksum.",
            null => $"The snapshot '{snapshot.File}' cannot be read.",
        };

    private async ValueTask<RestoreRead> RestoreSnapshotAsync(
        DocumentEngine engine,
        string databaseKey,
        SnapshotRecord snapshot,
        long restoreEpoch,
        CancellationToken cancellationToken)
    {
        if (VerifySnapshotFile(snapshot) is { } invalid)
        {
            return new StepFailure(invalid);
        }

        var working = Path.Combine(_options.RunDirectory, $".restore-{Guid.NewGuid():N}.tmp");
        if (PlatformMigrationFiles.CopyDurable(SnapshotPath(snapshot), working) is { } copyFailure)
        {
            return new StepFailure(copyFailure);
        }

        var restored = await engine.RestoreFromBackupAsync(databaseKey, working, restoreEpoch, RestoreAdmission.Operator, cancellationToken);
        DeleteQuietly(working);
        return restored switch
        {
            DatabaseRestored done => done,
            RestoreBusy busy => new StepFailure($"{busy.DatabaseKey} has {busy.ActiveReaders} active readers; stop the server first."),
            RestoreSuperseded superseded => new StepFailure(
                $"{superseded.DatabaseKey} is already at restore epoch {superseded.CurrentEpoch}, newer than {superseded.RestoreEpoch}."),
            StorageFailure failure => new StepFailure($"{databaseKey}: {failure.Detail}"),
        };
    }

    private static string? ResetDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            Directory.CreateDirectory(directory);
            return null;
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
        catch (UnauthorizedAccessException ex)
        {
            return ex.Message;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
