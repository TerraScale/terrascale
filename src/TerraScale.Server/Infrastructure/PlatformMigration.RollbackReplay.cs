using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private readonly record struct Replayed(long Applied, long Duplicate, long Superseded, long Waiting);

    private readonly union ReplayRead(Replayed, StepFailure);

    private async ValueTask<ReplayRead> ReplayIntoLegacyAsync(OpLogEntry[] ordered, CancellationToken cancellationToken)
    {
        var epoch = await RollbackStage.GetRestoreEpochAsync(PlatformMigrationLayout.SystemDb, cancellationToken);
        var (restoreEpoch, epochFailure) = Split(epoch);
        if (epochFailure is not null)
        {
            return new StepFailure($"{PlatformMigrationLayout.SystemDb}: {epochFailure}");
        }

        var total = new Replayed(0, 0, 0, 0);
        for (var offset = 0; offset < ordered.Length; offset += _options.BatchSize)
        {
            var batch = ordered.Skip(offset).Take(_options.BatchSize).ToArray();
            var applied = await RollbackStage.ApplyRemoteBatchAsync(PlatformMigrationLayout.SystemDb, batch, restoreEpoch, cancellationToken: cancellationToken);
            var step = applied switch
            {
                ApplyRemoteBatchResult result => Tally(batch, result),
                ApplyRemoteBatchPartial partial => new StepFailure($"{Describe(batch, partial.Applied)}: {partial.Failure.Detail}"),
                StorageFailure failure => new StepFailure(failure.Detail),
            };
            switch (step)
            {
                case Replayed counted:
                    total = new Replayed(
                        total.Applied + counted.Applied,
                        total.Duplicate + counted.Duplicate,
                        total.Superseded + counted.Superseded,
                        total.Waiting + counted.Waiting);
                    break;
                case StepFailure failure:
                    return failure;
            }
        }

        return total;
    }

    private static ReplayRead Tally(OpLogEntry[] batch, ApplyRemoteBatchResult result)
    {
        var accounted = result.AppliedCount + result.DuplicateCount + result.SupersededCount + result.DeferredCount + result.ParkedCount;
        if (accounted != batch.Length || result.StallReason is not null)
        {
            return new StepFailure(Describe(batch, result));
        }

        return new Replayed(result.AppliedCount, result.DuplicateCount, result.SupersededCount, result.DeferredCount + result.ParkedCount);
    }

    private static string Describe(OpLogEntry[] batch, ApplyRemoteBatchResult result)
    {
        var processed = result.AppliedCount + result.DuplicateCount + result.SupersededCount + result.DeferredCount + result.ParkedCount;
        var next = processed < batch.Length ? batch[processed] : null;
        var outcome = result.LastOutcome switch
        {
            RemoteOpApplied => "applied",
            RemoteOpDuplicate => "duplicate",
            RemoteOpSuperseded superseded => $"superseded by hlc {superseded.ExistingHlc} from {superseded.ExistingOrigin}",
            RemoteOpDeferred deferred => $"deferred: {deferred.Reason}",
            RemoteOpInvalid invalid => $"invalid: {invalid.Reason}",
            StorageFailure failure => failure.Detail,
            null => "no outcome",
        };
        var at = next is null ? "the end of the batch" : $"{next.Kind} {next.Collection}/{next.DocId}";
        return $"replay stopped at {at} after {result.AppliedCount} applied, {result.DuplicateCount} duplicate, {result.SupersededCount} superseded, "
            + $"{result.DeferredCount} deferred and {result.ParkedCount} parked of {batch.Length}; last outcome {outcome}"
            + (result.StallReason is { } reason ? $"; {reason}" : string.Empty);
    }
}
