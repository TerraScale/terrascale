using System.Collections.Frozen;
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

    private static readonly TimeSpan RemoteAnnounceInterval = TimeSpan.FromMilliseconds(50);

    private sealed class RemoteBatchTally
    {
        private readonly List<OpLogEntry> _appliedEntries = [];

        private readonly List<long> _seqsChangingOtherRows = [];

        private Action<IReadOnlyList<OpLogEntry>, IReadOnlySet<long>>? _announce;

        private TimeProvider? _clock;

        private TimeSpan _announceInterval;

        private int _announcedCount;

        private int _announcedChangingCount;

        private long _pendingSince;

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
            var step = Dispatch(entry, outcome);
            AnnounceIfDue();
            return step;
        }

        public void AnnounceTo(Action<IReadOnlyList<OpLogEntry>, IReadOnlySet<long>> announce, TimeProvider clock, TimeSpan interval)
        {
            _announce = announce;
            _clock = clock;
            _announceInterval = interval;
        }

        public void AnnounceIfDue()
        {
            if (_clock is { } clock && _announcedCount < _appliedEntries.Count && clock.GetElapsedTime(_pendingSince) >= _announceInterval)
            {
                Announce(final: false);
            }
        }

        public void AnnouncePending() => Announce(final: true);

        private void Announce(bool final)
        {
            if (_announce is not { } announce || _announcedCount == _appliedEntries.Count)
            {
                return;
            }

            IReadOnlyList<OpLogEntry> pending = final && _announcedCount == 0
                ? _appliedEntries
                : _appliedEntries.GetRange(_announcedCount, _appliedEntries.Count - _announcedCount);
            IReadOnlySet<long> changing = _announcedChangingCount == _seqsChangingOtherRows.Count
                ? FrozenSet<long>.Empty
                : _seqsChangingOtherRows.GetRange(_announcedChangingCount, _seqsChangingOtherRows.Count - _announcedChangingCount).ToFrozenSet();
            _announcedCount = _appliedEntries.Count;
            _announcedChangingCount = _seqsChangingOtherRows.Count;
            announce(pending, changing);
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
            AnnounceIfDue();
        }

        public bool RecordRetried(OpLogEntry entry, RemoteOpApplied applied)
        {
            AppliedCount++;
            ParkedCount = Math.Max(0, ParkedCount - 1);
            AddApplied(entry with { Seq = applied.LocalSeq }, applied.ChangedOtherRows);
            AnnounceIfDue();
            return true;
        }

        private void AddApplied(OpLogEntry entry, bool changedOtherRows)
        {
            if (_announcedCount == _appliedEntries.Count && _clock is { } clock)
            {
                _pendingSince = clock.GetTimestamp();
            }

            _appliedEntries.Add(entry);
            if (changedOtherRows)
            {
                _seqsChangingOtherRows.Add(entry.Seq);
            }
        }

        private BatchStep Applied(OpLogEntry entry, RemoteOpApplied applied)
        {
            AppliedCount++;
            ProcessedCount++;
            LastProcessedSourceSeq = entry.Seq;
            AddApplied(entry with { Seq = applied.LocalSeq }, applied.ChangedOtherRows);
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
