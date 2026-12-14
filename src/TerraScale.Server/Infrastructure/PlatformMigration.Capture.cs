using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private readonly record struct Captured(MigrationJournal Journal, long Applied, long Skipped);

    private readonly union CaptureRead(Captured, StepFailure);

    public async ValueTask<MigrationOutcome> CatchUpAsync(CancellationToken cancellationToken) =>
        await RunAsync(
            Open("catchup", static journal =>
                journal.Phase is MigrationPhase.Backfilled or MigrationPhase.Verified
                    ? null
                    : $"Catchup runs after the backfill and before cutover; the run is {journal.Phase}."),
            async journal =>
            {
                var captured = await CaptureAsync(journal, long.MaxValue, cancellationToken);
                return captured switch
                {
                    Captured done => Commit(
                        "catchup",
                        done.Journal with
                        {
                            Phase = done.Applied > 0 ? MigrationPhase.Backfilled : done.Journal.Phase,
                            Verified = done.Applied > 0 ? null : done.Journal.Verified,
                        },
                        $"Captured changes through seq {done.Journal.CaptureSeq}.",
                        [Pass("catchup", $"applied {Count(done.Applied)} changes, skipped {Count(done.Skipped)}, capture seq {Count(done.Journal.CaptureSeq)}")]),
                    StepFailure failure => new MigrationFailed("catchup", failure.Detail),
                };
            });

    public MigrationOutcome Fence() =>
        Run(
            Open("fence", journal =>
                journal.Phase is MigrationPhase.Planned or MigrationPhase.Snapshotted or MigrationPhase.Backfilled or MigrationPhase.Verified or MigrationPhase.CutOver
                    ? FenceNotHeldByOtherRun(journal)
                    : $"The run is {journal.Phase}; it cannot take the fence."),
            journal =>
            {
                var fence = new PlatformMigrationFenceRecord(journal.RunId, journal.Node, _time.GetUtcNow(), journal.Phase.ToString());
                return PlatformMigrationFence.Write(_options.DataDirectory, fence) switch
                {
                    PlatformFenceWritten written => Commit(
                        "fence",
                        journal,
                        $"Write fence placed at {written.Path}.",
                        [Pass("fence", $"{written.Path}; stop the server on this node before verify, cutover or rollback")]),
                    PlatformFenceUnreadable failure => new MigrationFailed("fence", failure.Detail),
                };
            });

    public MigrationOutcome Release() =>
        Run(
            Open("release", FenceHeldByRun),
            journal =>
            {
                var layout = journal.Phase == MigrationPhase.CutOver
                    ? $"start the server with {PlatformSplitVariable}=true"
                    : $"start the server with {PlatformSplitVariable}=false";
                return PlatformMigrationFence.Remove(_options.DataDirectory) switch
                {
                    PlatformFenceRemoved removed => Commit(
                        "release",
                        journal,
                        $"Write fence removed from {removed.Path}.",
                        [Pass("release", $"fence removed; {layout}")]),
                    PlatformFenceAbsent => Report("release", journal, [Pass("release", $"no fence was present; {layout}")]),
                    PlatformFenceUnreadable failure => new MigrationFailed("release", failure.Detail),
                };
            });

    public const string PlatformSplitVariable = "TS_PLATFORM_SPLIT";

    private async ValueTask<CaptureRead> CaptureAsync(MigrationJournal journal, long throughSeq, CancellationToken cancellationToken)
    {
        var (legacy, schemaFailure) = Split(await ListCollectionsAsync(Rehearsal, PlatformMigrationLayout.SystemDb, cancellationToken));
        if (schemaFailure is not null)
        {
            return new StepFailure(schemaFailure);
        }

        var edges = CascadeEdges(legacy);
        var current = journal;
        long applied = 0, skipped = 0;
        while (current.CaptureSeq < throughSeq)
        {
            var feed = await ReadFeedAsync(Live, PlatformMigrationLayout.SystemDb, current.CaptureSeq, cancellationToken);
            var (page, feedFailure) = Split(feed);
            if (page is null)
            {
                return new StepFailure(feedFailure ?? "The change log could not be read.");
            }

            var entries = page.Entries.Where(entry => entry.Seq <= throughSeq).ToArray();
            if (entries.Length == 0)
            {
                break;
            }

            var relevant = entries
                .Where(static entry => !string.Equals(entry.Collection, PlatformMigrationLayout.LayoutCollection, StringComparison.Ordinal))
                .ToArray();
            skipped += entries.Length - relevant.Length;
            var result = await ApplyCapturedAsync(edges, relevant, cancellationToken);
            var (count, failure) = Split(result);
            if (failure is not null)
            {
                _ = SaveJournal(current);
                return new StepFailure(failure);
            }

            applied += count;
            current = current with { CaptureSeq = entries[^1].Seq };
            if (SaveJournal(current) is { } saveFailure)
            {
                return new StepFailure($"The journal could not be saved: {saveFailure}");
            }
        }

        return new Captured(current, applied, skipped);
    }

    private async ValueTask<string?> QuietWindowAsync(DocumentEngine engine, string[] databaseKeys, CancellationToken cancellationToken)
    {
        var before = new List<long>();
        foreach (var databaseKey in databaseKeys)
        {
            var (seq, failure) = Split(await LastSeqAsync(engine, databaseKey, cancellationToken));
            if (failure is not null)
            {
                return failure;
            }

            before.Add(seq);
        }

        await Task.Delay(_options.QuietWindow, _time, cancellationToken);
        for (var index = 0; index < databaseKeys.Length; index++)
        {
            var (seq, failure) = Split(await LastSeqAsync(engine, databaseKeys[index], cancellationToken));
            if (failure is not null)
            {
                return failure;
            }

            if (seq != before[index])
            {
                return $"{databaseKeys[index]} moved from seq {before[index].ToString(CultureInfo.InvariantCulture)} to {seq.ToString(CultureInfo.InvariantCulture)} "
                    + $"during the {_options.QuietWindow.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s quiet window; stop the server on this node.";
            }
        }

        return null;
    }
}
