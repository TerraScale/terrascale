using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private enum BatchStep
    {
        Continue,
        Stop,
    }

    private sealed class RemoteBatchTally
    {
        private readonly List<OpLogEntry> _appliedEntries = [];

        public int AppliedCount { get; private set; }

        public int DuplicateCount { get; private set; }

        public int SupersededCount { get; private set; }

        public int DeferredCount { get; private set; }

        public int ParkedCount { get; private set; }

        public long LastProcessedSourceSeq { get; private set; }

        public int ProcessedCount { get; private set; }

        public StorageFailure? Failure { get; private set; }

        public ApplyRemoteOpOutcome? LastOutcome { get; private set; }

        public BatchStep Record(OpLogEntry entry, ApplyRemoteOpOutcome outcome)
        {
            LastOutcome = outcome;
            return Dispatch(entry, outcome);
        }

        private BatchStep Dispatch(OpLogEntry entry, ApplyRemoteOpOutcome outcome) => outcome switch
        {
            RemoteOpApplied applied => Applied(entry, applied),
            RemoteOpDuplicate => Duplicate(entry),
            RemoteOpSuperseded => Superseded(entry),
            RemoteOpDeferred => Deferred(),
            RemoteOpInvalid => Invalid(entry),
            StorageFailure failure => Failed(failure),
        };

        public void Fail(StorageFailure failure) => Failure ??= failure;

        public ApplyRemoteBatchResult ToResult() => new(
            AppliedCount,
            DuplicateCount,
            SupersededCount,
            DeferredCount,
            LastProcessedSourceSeq,
            _appliedEntries)
        {
            LastOutcome = LastOutcome,
            ParkedCount = ParkedCount,
        };

        public void RecordParked(OpLogEntry entry)
        {
            ParkedCount++;
            ProcessedCount++;
            LastProcessedSourceSeq = entry.Seq;
        }

        public bool RecordRetried(OpLogEntry entry, RemoteOpApplied applied)
        {
            AppliedCount++;
            ParkedCount = Math.Max(0, ParkedCount - 1);
            _appliedEntries.Add(entry with { Seq = applied.LocalSeq });
            return true;
        }

        private BatchStep Applied(OpLogEntry entry, RemoteOpApplied applied)
        {
            AppliedCount++;
            ProcessedCount++;
            LastProcessedSourceSeq = entry.Seq;
            _appliedEntries.Add(entry with { Seq = applied.LocalSeq });
            return BatchStep.Continue;
        }

        private BatchStep Duplicate(OpLogEntry entry)
        {
            DuplicateCount++;
            ProcessedCount++;
            LastProcessedSourceSeq = entry.Seq;
            return BatchStep.Continue;
        }

        private BatchStep Superseded(OpLogEntry entry)
        {
            SupersededCount++;
            ProcessedCount++;
            LastProcessedSourceSeq = entry.Seq;
            return BatchStep.Continue;
        }

        private BatchStep Deferred()
        {
            DeferredCount++;
            return BatchStep.Stop;
        }

        private BatchStep Invalid(OpLogEntry entry)
        {
            ProcessedCount++;
            LastProcessedSourceSeq = entry.Seq;
            return BatchStep.Continue;
        }

        private BatchStep Failed(StorageFailure failure)
        {
            Failure = failure;
            return BatchStep.Stop;
        }
    }
}
