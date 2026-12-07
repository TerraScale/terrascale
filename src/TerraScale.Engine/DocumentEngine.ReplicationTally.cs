using System.Collections.Frozen;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private enum BatchStep
    {
        Continue,
        Stop,
    }

    private readonly record struct PendingDeadLetter(
        OpLogEntry Entry,
        string SourcePeer,
        string ReasonCode,
        string Reason,
        int Attempts,
        string? FirstAttemptAt)
    {
        public string? LetterId { get; init; }

        public string WaitKey { get; init; } = string.Empty;
    }

    private static readonly TimeSpan RemoteAnnounceInterval = TimeSpan.FromMilliseconds(50);

    private sealed class RemoteBatchTally(string? sourcePeerNode)
    {
        private readonly List<OpLogEntry> _appliedEntries = [];

        private readonly List<long> _seqsChangingOtherRows = [];

        private Action<IReadOnlyList<OpLogEntry>, IReadOnlySet<long>>? _announce;

        private TimeProvider? _clock;

        private TimeSpan _announceInterval;

        private int _announcedCount;

        private int _announcedChangingCount;

        private long _pendingSince;

        private readonly List<PendingDeadLetter> _deadLetters = [];

        private readonly List<string> _resolvedOpIds = [];

        public List<PendingDeadLetter> DeadLetters => _deadLetters;

        public List<string> ResolvedOpIds => _resolvedOpIds;

        public IReadOnlyList<OpLogEntry> AppliedEntries => _appliedEntries;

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

            AnnounceIfDue();
        }

        public int AppliedCount { get; private set; }

        public int DuplicateCount { get; private set; }

        public int SupersededCount { get; private set; }

        public int ParkedCount { get; private set; }

        public int DeadLetteredCount { get; private set; }

        public long LastProcessedSourceSeq { get; private set; }

        public int ProcessedCount { get; private set; }

        public StorageFailure? Failure { get; private set; }

        public ApplyRemoteOpOutcome? LastOutcome { get; private set; }

        public void Fail(StorageFailure failure) => Failure ??= failure;

        public ApplyRemoteBatchResult ToResult() => new(
            AppliedCount,
            DuplicateCount,
            SupersededCount,
            LastProcessedSourceSeq,
            _appliedEntries)
        {
            LastOutcome = LastOutcome,
            ParkedCount = ParkedCount,
            DeadLetteredCount = DeadLetteredCount,
        };

        public void Note(ApplyRemoteOpOutcome outcome) => LastOutcome = outcome;

        public BatchStep RecordParked(OpLogEntry entry)
        {
            AnnounceIfDue();
            ParkedCount++;
            Processed(entry);
            return BatchStep.Continue;
        }

        public BatchStep DeadLettered(OpLogEntry entry, string reasonCode, string reason, string waitKey)
        {
            DeadLetteredCount++;
            Processed(entry);
            _deadLetters.Add(new PendingDeadLetter(entry, sourcePeerNode ?? string.Empty, reasonCode, reason, 1, null) { WaitKey = waitKey });
            return BatchStep.Continue;
        }

        public void RecordRetried(OpLogEntry entry, RemoteOpApplied applied)
        {
            AppliedCount++;
            AddApplied(entry with { Seq = applied.LocalSeq }, applied.ChangedOtherRows);
            _resolvedOpIds.Add(entry.OpId);
        }

        public void RecordMovedToDeadLetters() => DeadLetteredCount++;

        public BatchStep Applied(OpLogEntry entry, RemoteOpApplied applied)
        {
            LastOutcome = applied;
            RecordRetried(entry, applied);
            Processed(entry);
            return BatchStep.Continue;
        }

        public BatchStep Duplicate(OpLogEntry entry, RemoteOpDuplicate duplicate)
        {
            LastOutcome = duplicate;
            DuplicateCount++;
            Processed(entry);
            return BatchStep.Continue;
        }

        public BatchStep Superseded(OpLogEntry entry, RemoteOpSuperseded superseded)
        {
            LastOutcome = superseded;
            SupersededCount++;
            Processed(entry);
            if (!string.IsNullOrWhiteSpace(entry.OpId))
            {
                _resolvedOpIds.Add(entry.OpId);
            }

            return BatchStep.Continue;
        }

        public BatchStep Invalid(OpLogEntry entry, RemoteOpInvalid invalid)
        {
            LastOutcome = invalid;
            return DeadLettered(entry, DeadLetterReasons.Invalid, invalid.Reason, string.Empty);
        }

        public BatchStep Failed(StorageFailure failure)
        {
            LastOutcome = failure;
            Failure = failure;
            return BatchStep.Stop;
        }

        private void Processed(OpLogEntry entry)
        {
            ProcessedCount++;
            LastProcessedSourceSeq = entry.Seq;
        }
    }
}
