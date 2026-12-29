using System.Collections.Frozen;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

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
    }

    private sealed class SchemaCache
    {
        public Dictionary<string, CollectionDefinition>? Loaded { get; set; }
    }

    private static readonly TimeSpan RemoteAnnounceInterval = TimeSpan.FromMilliseconds(50);

    private sealed class RemoteBatchTally(string? sourcePeerNode)
    {
        public string DatabaseKey { get; init; } = string.Empty;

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

        public Dictionary<string, int>? StaleIncarnations { get; private set; }

        public bool LoggedSuperseded { get; private set; }

        public void NoteSuperseded(OpLogEntry entry, RemoteOpSuperseded superseded)
        {
            LoggedSuperseded = true;
            if (superseded.DisplacedDocument && _announce is { } announce)
            {
                Announce(final: false);
                var invalidation = entry with { Seq = superseded.LocalSeq, Kind = CommittedOpBatch.CollectionInvalidated, DocId = null, Payload = "{}" };
                announce([invalidation], new HashSet<long> { superseded.LocalSeq });
            }

            if (superseded.ByEarlierDrop)
            {
                StaleIncarnations ??= new Dictionary<string, int>(StringComparer.Ordinal);
                StaleIncarnations[entry.Collection] = StaleIncarnations.GetValueOrDefault(entry.Collection) + 1;
            }
        }

        private void NoteUndone(OpLogEntry entry, long localSeq, DeleteUndone undone)
        {
            DeleteUndoCounters.Add(undone);
            if (undone.Collections.Count == 0 || _announce is not { } announce)
            {
                return;
            }

            Announce(final: false);
            var invalidations = new List<OpLogEntry>(undone.Collections.Count);
            foreach (var collection in undone.Collections)
            {
                invalidations.Add(entry with { Seq = localSeq, Kind = CommittedOpBatch.CollectionInvalidated, Collection = collection, DocId = null, Payload = "{}" });
            }

            announce(invalidations, new HashSet<long> { localSeq });
        }

        public List<string> ResolvedOpIds => _resolvedOpIds;

        public List<OpLogEntry> AppliedEntries => _appliedEntries;

        public SchemaCache Schemas { get; } = new();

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

        public int DeferredCount { get; private set; }

        public string? StallReason { get; private set; }

        public int? LetterRoom { get; set; }

        public bool Waiters { get; set; }

        public bool MoreDue { get; set; }

        public long LastProcessedSourceSeq { get; private set; }

        public long CommittedPeerCursor { get; set; }

        public int ProcessedCount { get; private set; }

        public StorageFailure? Failure { get; private set; }

        public StorageFailure? RetryFailure { get; private set; }

        public ApplyRemoteOpOutcome? LastOutcome { get; private set; }

        public void NoteRetryFailure(StorageFailure failure) => RetryFailure ??= failure;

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
            InvalidCount = _deadLetters.Count,
            StallReason = StallReason,
            CommittedPeerCursor = CommittedPeerCursor,
        };

        public void Note(ApplyRemoteOpOutcome outcome) => LastOutcome = outcome;

        public BatchStep RecordParked(OpLogEntry entry)
        {
            AnnounceIfDue();
            ParkedCount++;
            Waiters = true;
            Processed(entry);
            return BatchStep.Continue;
        }

        public BatchStep Stalled(ApplyRemoteOpOutcome outcome, string reason)
        {
            LastOutcome = outcome;
            DeferredCount++;
            StallReason = reason;
            return BatchStep.Stop;
        }

        public void RecordRetried(OpLogEntry entry, RemoteOpApplied applied)
        {
            AppliedCount++;
            AddApplied(entry with { Seq = applied.LocalSeq }, applied.ChangedOtherRows);
            if (applied.Undone is { } undone)
            {
                NoteUndone(entry, applied.LocalSeq, undone);
            }
            _resolvedOpIds.Add(entry.OpId);
            if (!IsDocumentKind(entry.Kind))
            {
                Schemas.Loaded = null;
            }
        }

        public void Resolve(string letterId) => _resolvedOpIds.Add(letterId);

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
            NoteSuperseded(entry, superseded);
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
            Processed(entry);
            _deadLetters.Add(new PendingDeadLetter(entry, sourcePeerNode ?? string.Empty, DeadLetterReasons.Invalid, invalid.Reason, 1, null));
            return BatchStep.Continue;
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
