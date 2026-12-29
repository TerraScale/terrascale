using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using TerraScale.Engine;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueMetricsRecorder
{
    public const string OtherDatabaseName = "_other";

    public const string OtherQueueName = "other";

    public const string DatabaseTombstoneQueue = "*";

    public const int DefaultMaxTrackedQueues = 4096;

    public const int DefaultMaxOtherProjects = 512;

    public const int DefaultMaxTrackedLeases = 16_384;

    private const int MaxTombstones = 4096;

    private const long MinuteCacheWindowMs = 250;

    private const long LeaseSweepAgeMs = 3_600_000;

    private readonly AnalyticsConfig _config;
    private readonly TimeProvider _time;
    private readonly bool _isSystemTime;
    private readonly int _maxTrackedQueues;
    private readonly int _maxOtherProjects;
    private readonly int _maxTrackedLeases;

    private readonly ConcurrentDictionary<QueueSlotKey, QueueSlot> _slots = new();
    private readonly ConcurrentDictionary<string, QueueSlot> _otherSlots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LeaseTiming> _leases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<QueueSlotKey, long> _pendingTombstones = new();
    private readonly ConcurrentDictionary<QueueSlotKey, long> _recentTombstones = new();
    private readonly ConcurrentQueue<CompletedBucket> _completed = new();

    private int _trackedQueueCount;
    private int _otherProjectCount;
    private int _trackedLeaseCount;
    private long _overflowEvents;
    private long _droppedLeaseTimings;
    private long _cachedTick = long.MinValue;
    private long _cachedUtcMs;
    private volatile bool _enabled = true;

    public QueueMetricsRecorder(AnalyticsConfig config, TimeProvider time)
        : this(
            config,
            time,
            ParseLimit("TS_QUEUE_METRICS_MAX_QUEUES", DefaultMaxTrackedQueues, 1),
            ParseLimit("TS_QUEUE_METRICS_MAX_OTHER_PROJECTS", DefaultMaxOtherProjects, 1),
            ParseLimit("TS_QUEUE_METRICS_MAX_LEASES", DefaultMaxTrackedLeases, 64))
    {
    }

    public QueueMetricsRecorder(
        AnalyticsConfig config,
        TimeProvider time,
        int maxTrackedQueues,
        int maxOtherProjects = DefaultMaxOtherProjects,
        int maxTrackedLeases = DefaultMaxTrackedLeases)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(time);
        _config = config;
        _time = time;
        _isSystemTime = ReferenceEquals(time, TimeProvider.System);
        _maxTrackedQueues = Math.Max(1, maxTrackedQueues);
        _maxOtherProjects = Math.Max(1, maxOtherProjects);
        _maxTrackedLeases = Math.Max(64, maxTrackedLeases);
    }

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public int MaxTrackedQueues => _maxTrackedQueues;

    public int TrackedQueues => Volatile.Read(ref _trackedQueueCount);

    public int OtherProjects => Volatile.Read(ref _otherProjectCount);

    public int TrackedLeases => Volatile.Read(ref _trackedLeaseCount);

    public long OverflowEvents => Interlocked.Read(ref _overflowEvents);

    public long DroppedLeaseTimings => Interlocked.Read(ref _droppedLeaseTimings);

    public void Record(string databaseKey, QueueCommand command, QueueOutcome outcome)
    {
        if (!_enabled)
        {
            return;
        }

        if (outcome is QueueFailure or StorageFailure)
        {
            return;
        }

        switch (command)
        {
            case SendQueueCommand send when outcome is QueueSent sent:
                RecordSend(databaseKey, send, sent);
                break;
            case ReceiveQueueCommand receive when outcome is QueueReceived received:
                RecordReceive(databaseKey, receive.Queue, received);
                break;
            case SettleQueueCommand settle when outcome is QueueMutation mutation:
                RecordSettle(databaseKey, settle, mutation);
                break;
            case ReplayQueueCommand replay when outcome is QueueReplayed replayed:
                if (replayed.Replayed > 0)
                {
                    RecordDelta(databaseKey, replay.Queue, replayed: replayed.Replayed);
                }
                break;
            case PurgeQueueCommand purge when outcome is QueuePurged purged:
                if (purged.Purged > 0)
                {
                    RecordDelta(databaseKey, purge.Queue, purged: purged.Purged);
                }
                break;
            case GetQueueCommand when outcome is QueueStats stats:
                RecordStats(databaseKey, stats);
                break;
            case ConfigureQueueCommand when outcome is QueueStats configured:
                RecordStats(databaseKey, configured);
                break;
            case ListQueues when outcome is QueueList list:
                for (var i = 0; i < list.Queues.Count; i++)
                {
                    RecordStats(databaseKey, list.Queues[i]);
                }
                break;
            case DeleteQueueCommand when outcome is QueueDeleted deleted && deleted.Done:
                RecordDelete(databaseKey, deleted);
                break;
            default:
                break;
        }
    }

    public void RecordStats(string databaseKey, QueueStats stats, bool updateRefreshTime = true)
    {
        if (!_enabled || !TryResolveSlot(databaseKey, stats.Name, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        if (updateRefreshTime)
        {
            Volatile.Write(ref slot.LastGaugeRefreshMs, nowMs);
        }
        var minute = FloorMinute(nowMs);
        var bucket = EnterBucket(slot, minute);
        try
        {
            MarkAlive(slot, bucket, nowMs);
            var oldestAge = stats.OldestReadyAt is { } oldest ? Math.Max(0, nowMs - oldest.ToUnixTimeMilliseconds()) : -1;
            var lastRecv = stats.LastReceivedAt?.ToUnixTimeMilliseconds() ?? -1;
            var oldestExpired = stats.OldestExpiredLeaseAt?.ToUnixTimeMilliseconds() ?? -1;
            WriteGauge(
                slot,
                bucket,
                stats.Ready,
                stats.Delayed,
                stats.InFlight,
                stats.Dead,
                oldestAge,
                lastRecv,
                nowMs,
                stats.ExpiredLeases,
                oldestExpired,
                stats.MaxAttempts,
                stats.VisibilitySeconds);
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlightWriters);
        }
    }

    public void RecordTransactionEnqueue(string databaseKey, string queue, long bytes)
    {
        if (!_enabled || !TryResolveSlot(databaseKey, queue, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        Volatile.Write(ref slot.LastActivityMs, nowMs);
        var bucket = EnterBucket(slot, FloorMinute(nowMs));
        try
        {
            MarkAlive(slot, bucket, nowMs);
            Interlocked.Increment(ref bucket.Sent);
            if (bytes > 0)
            {
                Interlocked.Add(ref bucket.BytesSent, bytes);
            }
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlightWriters);
        }
    }

    public void RecordAckBatch(string databaseKey, string queue, IReadOnlyList<AckQueueBatchItem> items, AckQueueBatchOutcome outcome)
    {
        if (!_enabled || outcome.AckedCount <= 0 || !TryResolveSlot(databaseKey, queue, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        var nowTick = Environment.TickCount64;
        Volatile.Write(ref slot.LastActivityMs, nowMs);
        var count = Math.Min(items.Count, outcome.Results.Length);
        long acked = 0;
        var removedLeases = 0;
        var processMax = 0L;
        Span<int> histCounts = stackalloc int[QueueHistogram.Buckets];
        var bucket = EnterBucket(slot, FloorMinute(nowMs));
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (outcome.Results[i] is not QueueMutation)
                {
                    continue;
                }

                acked++;
                if (_leases.TryRemove(items[i].Lease, out var timing))
                {
                    removedLeases++;
                    var processMs = Math.Max(0, nowTick - timing.ReceivedTick);
                    histCounts[QueueHistogram.IndexFor(processMs)]++;
                    if (processMs > processMax) { processMax = processMs; }
                }
            }

            if (removedLeases > 0)
            {
                Interlocked.Add(ref _trackedLeaseCount, -removedLeases);
                for (var b = 0; b < QueueHistogram.Buckets; b++)
                {
                    if (histCounts[b] > 0) { Interlocked.Add(ref bucket.ProcessHist[b], histCounts[b]); }
                }
                if (processMax > 0) { UpdateMax(ref bucket.ProcessMaxMs, processMax); }
            }

            if (acked > 0)
            {
                Interlocked.Add(ref bucket.Acknowledged, acked);
            }
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlightWriters);
        }
    }

    public IReadOnlyList<QueueSlotTarget> GetActiveSlots()
    {
        if (_slots.IsEmpty)
        {
            return [];
        }

        var nowMs = NowMs();
        var result = new List<QueueSlotTarget>(Math.Min(_slots.Count, 256));
        foreach (var (_, slot) in _slots)
        {
            if (slot.IsOther || slot.DatabaseKey.Length == 0)
            {
                continue;
            }

            if (nowMs - Volatile.Read(ref slot.LastActivityMs) <= LeaseSweepAgeMs)
            {
                result.Add(new QueueSlotTarget(slot.DatabaseKey, slot.Queue, Volatile.Read(ref slot.LastGaugeRefreshMs)));
            }
        }

        return result;
    }

    public IReadOnlyList<QueueBucketDelta> Drain()
    {
        var merged = new Dictionary<QueueBucketKey, QueueBucketValues>();
        while (_completed.TryDequeue(out var completed))
        {
            WaitForWriters(completed.Bucket);
            MergeInto(merged, completed.Slot, completed.Bucket);
        }

        foreach (var (_, slot) in _slots)
        {
            DrainSlotCurrent(slot, merged);
        }

        foreach (var (_, slot) in _otherSlots)
        {
            DrainSlotCurrent(slot, merged);
        }

        DrainPendingTombstones(merged);
        SweepStaleLeases();

        if (merged.Count == 0)
        {
            return [];
        }

        var result = new QueueBucketDelta[merged.Count];
        var index = 0;
        foreach (var (key, values) in merged)
        {
            result[index++] = new QueueBucketDelta(key, values);
        }

        return result;
    }

    public void Restore(IReadOnlyList<QueueBucketDelta> deltas)
    {
        for (var i = 0; i < deltas.Count; i++)
        {
            var delta = deltas[i];
            if (delta.Values.DeletedAtMs > 0)
            {
                RecordTombstone(new QueueSlotKey($"p_{delta.Key.ProjectId}_{delta.Key.Database}", delta.Key.Queue), delta.Values.DeletedAtMs);
            }

            if (string.Equals(delta.Key.Queue, DatabaseTombstoneQueue, StringComparison.Ordinal))
            {
                continue;
            }

            if (TryResolveByProjectDatabase(delta.Key.ProjectId, delta.Key.Database, delta.Key.Queue, out var slot))
            {
                var bucket = new QueueBucket(delta.Key.BucketEpoch);
                CopyInto(delta.Values, bucket);
                bucket.Retired = 1;
                _completed.Enqueue(new CompletedBucket(slot, bucket));
            }
        }
    }

    public IReadOnlyList<QueueBucketDelta> SnapshotLive(string projectId, string? database, string? queue, long startEpoch, long endEpoch)
    {
        var result = new List<QueueBucketDelta>();
        foreach (var (_, slot) in _slots)
        {
            if (!Matches(slot, projectId, database, queue))
            {
                continue;
            }

            AppendSlotLive(slot, startEpoch, endEpoch, result);
        }

        if (queue is null && database is null && _otherSlots.TryGetValue(projectId, out var other))
        {
            AppendSlotLive(other, startEpoch, endEpoch, result);
        }

        foreach (var completed in _completed)
        {
            if (!Matches(completed.Slot, projectId, database, queue))
            {
                continue;
            }

            var epoch = completed.Bucket.MinuteEpoch;
            if (epoch < startEpoch || epoch >= endEpoch)
            {
                continue;
            }

            var values = Extract(completed.Bucket);
            if (!values.IsEmpty)
            {
                result.Add(new QueueBucketDelta(new QueueBucketKey(epoch, completed.Slot.ProjectId, completed.Slot.Database, completed.Slot.Queue, _config.Region), values));
            }
        }

        return result;
    }

    public IReadOnlyList<QueueGaugeState> SnapshotLiveGauges(string projectId, string? database)
    {
        var result = new List<QueueGaugeState>();
        foreach (var (_, slot) in _slots)
        {
            if (!Matches(slot, projectId, database, null))
            {
                continue;
            }

            var observed = Volatile.Read(ref slot.GaugeObservedAtMs);
            var alive = Volatile.Read(ref slot.AliveAtMs);
            if (observed == 0 && alive == 0)
            {
                continue;
            }

            var oldest = Volatile.Read(ref slot.GaugeOldestReadyAgeMs);
            var lastRecv = Volatile.Read(ref slot.GaugeLastReceivedAtMs);
            var maxAttempts = Volatile.Read(ref slot.GaugeMaxAttempts);
            var visibility = Volatile.Read(ref slot.GaugeVisibilitySeconds);
            var expired = Volatile.Read(ref slot.GaugeExpiredLeases);
            var oldestExpired = Volatile.Read(ref slot.GaugeOldestExpiredLeaseAtMs);
            result.Add(new QueueGaugeState(
                slot.ProjectId,
                slot.Database,
                slot.Queue,
                _config.Region,
                Volatile.Read(ref slot.GaugeReady),
                Volatile.Read(ref slot.GaugeDelayed),
                Volatile.Read(ref slot.GaugeInFlight),
                Volatile.Read(ref slot.GaugeDead),
                oldest >= 0 ? oldest : null,
                lastRecv >= 0 ? lastRecv : null,
                observed,
                maxAttempts > 0 ? expired : null,
                maxAttempts > 0 && oldestExpired >= 0 ? oldestExpired : null,
                maxAttempts > 0 ? maxAttempts : null,
                maxAttempts > 0 ? visibility : null,
                alive > 0 ? alive : null,
                null));
        }

        foreach (var (key, deletedAtMs) in _pendingTombstones)
        {
            if (!TieredStorageService.TryParseDatabaseKey(key.DatabaseKey, out var tombProject, out var tombDb))
            {
                continue;
            }

            if (!string.Equals(tombProject, projectId, StringComparison.Ordinal)
                || (database is not null && !string.Equals(tombDb, database, StringComparison.Ordinal)))
            {
                continue;
            }

            result.Add(new QueueGaugeState(
                tombProject,
                tombDb,
                key.Queue,
                _config.Region,
                0,
                0,
                0,
                0,
                null,
                null,
                0,
                null,
                null,
                null,
                null,
                null,
                deletedAtMs));
        }

        if (database is null && _otherSlots.TryGetValue(projectId, out var other))
        {
            var observed = Volatile.Read(ref other.GaugeObservedAtMs);
            if (observed > 0)
            {
                result.Add(new QueueGaugeState(
                    other.ProjectId,
                    other.Database,
                    other.Queue,
                    _config.Region,
                    Volatile.Read(ref other.GaugeReady),
                    Volatile.Read(ref other.GaugeDelayed),
                    Volatile.Read(ref other.GaugeInFlight),
                    Volatile.Read(ref other.GaugeDead),
                    null,
                    null,
                    observed));
            }
        }

        return result;
    }

    private void RecordSend(string databaseKey, SendQueueCommand send, QueueSent sent)
    {
        var count = Math.Min(send.Messages.Count, sent.Messages.Count);
        long accepted = 0;
        long bytes = 0;
        for (var i = 0; i < count; i++)
        {
            if (!sent.Messages[i].Duplicate)
            {
                accepted++;
                bytes += send.Messages[i].BodyUtf8Span().Length;
            }
        }

        if (accepted == 0)
        {
            return;
        }

        if (!TryResolveSlot(databaseKey, send.Queue, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        Volatile.Write(ref slot.LastActivityMs, nowMs);
        var bucket = EnterBucket(slot, FloorMinute(nowMs));
        try
        {
            MarkAlive(slot, bucket, nowMs);
            Interlocked.Add(ref bucket.Sent, accepted);
            if (bytes > 0)
            {
                Interlocked.Add(ref bucket.BytesSent, bytes);
            }
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlightWriters);
        }
    }

    private void RecordReceive(string databaseKey, string queue, QueueReceived received)
    {
        var count = received.Messages.Count;
        var deadLettered = received.DeadLettered;
        var leasesExpired = Math.Max(0, received.LeasesExpired - received.DeadLettered);
        if ((count == 0 && deadLettered == 0 && leasesExpired == 0) || !TryResolveSlot(databaseKey, queue, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        var nowTick = Environment.TickCount64;
        Volatile.Write(ref slot.LastActivityMs, nowMs);
        if (count > 0)
        {
            Volatile.Write(ref slot.GaugeLastReceivedAtMs, nowMs);
        }
        var bucket = EnterBucket(slot, FloorMinute(nowMs));
        try
        {
            if (count > 0)
            {
                MarkAlive(slot, bucket, nowMs);
                Interlocked.Add(ref bucket.Received, count);
                if (count == 1)
                {
                    var delivery = received.Messages[0];
                    var readyMs = delivery.ReadyAtMs > 0 ? delivery.ReadyAtMs : delivery.EnqueuedAt.ToUnixTimeMilliseconds();
                    var waitMs = Math.Max(0, nowMs - readyMs);
                    RecordHistogram(ref bucket.WaitHist, ref bucket.WaitMaxMs, waitMs);
                    TrackLease(delivery.Lease, nowTick);
                }
                else
                {
                    Span<int> histCounts = stackalloc int[QueueHistogram.Buckets];
                    var waitMax = 0L;
                    var tracked = 0;
                    var canTrack = Volatile.Read(ref _trackedLeaseCount) < _maxTrackedLeases;
                    var addedCount = 0;
                    var droppedCount = 0;
                    if (canTrack)
                    {
                        var reserved = Interlocked.Add(ref _trackedLeaseCount, count);
                        if (reserved > _maxTrackedLeases)
                        {
                            var allow = Math.Max(0, count - (reserved - _maxTrackedLeases));
                            if (count - allow > 0) { Interlocked.Add(ref _trackedLeaseCount, -(count - allow)); }
                            tracked = allow;
                            droppedCount = count - allow;
                        }
                        else
                        {
                            tracked = count;
                        }
                    }
                    else
                    {
                        droppedCount = count;
                    }
                    for (var i = 0; i < count; i++)
                    {
                        var delivery = received.Messages[i];
                        var readyMs = delivery.ReadyAtMs > 0 ? delivery.ReadyAtMs : delivery.EnqueuedAt.ToUnixTimeMilliseconds();
                        var waitMs = Math.Max(0, nowMs - readyMs);
                        histCounts[QueueHistogram.IndexFor(waitMs)]++;
                        if (waitMs > waitMax) { waitMax = waitMs; }
                        if (i < tracked && delivery.Lease.Length > 0 && _leases.TryAdd(delivery.Lease, new LeaseTiming(nowTick)))
                        {
                            addedCount++;
                        }
                    }
                    var unused = tracked - addedCount;
                    if (unused > 0) { Interlocked.Add(ref _trackedLeaseCount, -unused); }
                    if (droppedCount > 0) { Interlocked.Add(ref _droppedLeaseTimings, droppedCount); }
                    for (var b = 0; b < QueueHistogram.Buckets; b++)
                    {
                        if (histCounts[b] > 0) { Interlocked.Add(ref bucket.WaitHist[b], histCounts[b]); }
                    }
                    if (waitMax > 0) { UpdateMax(ref bucket.WaitMaxMs, waitMax); }
                }

                Volatile.Write(ref bucket.HasGauge, 1);
                Volatile.Write(ref bucket.LastReceivedAtMs, nowMs);
                Volatile.Write(ref bucket.ObservedAtMs, nowMs);
            }

            if (deadLettered > 0)
            {
                Interlocked.Add(ref bucket.DeadLettered, deadLettered);
            }

            if (leasesExpired > 0)
            {
                Interlocked.Add(ref bucket.LeasesExpired, leasesExpired);
            }
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlightWriters);
        }
    }

    private void RecordSettle(string databaseKey, SettleQueueCommand settle, QueueMutation mutation)
    {
        if (!TryResolveSlot(databaseKey, settle.Queue, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        Volatile.Write(ref slot.LastActivityMs, nowMs);

        if (settle.Action == "ack")
        {
            var hasTiming = _leases.TryRemove(settle.Lease, out var timing);
            if (hasTiming)
            {
                Interlocked.Decrement(ref _trackedLeaseCount);
            }

            var bucket = EnterBucket(slot, FloorMinute(nowMs));
            try
            {
                Interlocked.Increment(ref bucket.Acknowledged);
                if (hasTiming)
                {
                    var processMs = Math.Max(0, Environment.TickCount64 - timing.ReceivedTick);
                    RecordHistogram(ref bucket.ProcessHist, ref bucket.ProcessMaxMs, processMs);
                }
            }
            finally
            {
                Interlocked.Decrement(ref bucket.InFlightWriters);
            }

            return;
        }

        if (settle.Action is "retry" or "deadLetter")
        {
            if (_leases.TryRemove(settle.Lease, out _))
            {
                Interlocked.Decrement(ref _trackedLeaseCount);
            }

            var bucket = EnterBucket(slot, FloorMinute(nowMs));
            try
            {
                if (mutation.DeadLettered)
                {
                    Interlocked.Increment(ref bucket.DeadLettered);
                }
                else
                {
                    Interlocked.Increment(ref bucket.Retried);
                }
            }
            finally
            {
                Interlocked.Decrement(ref bucket.InFlightWriters);
            }
        }
    }

    private void RecordDelta(string databaseKey, string queue, long replayed = 0, long purged = 0)
    {
        if (!TryResolveSlot(databaseKey, queue, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        Volatile.Write(ref slot.LastActivityMs, nowMs);
        var bucket = EnterBucket(slot, FloorMinute(nowMs));
        try
        {
            if (replayed > 0)
            {
                Interlocked.Add(ref bucket.Replayed, replayed);
            }

            if (purged > 0)
            {
                Interlocked.Add(ref bucket.Purged, purged);
            }
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlightWriters);
        }
    }

    private void TrackLease(string lease, long receivedTick)
    {
        if (string.IsNullOrEmpty(lease))
        {
            return;
        }

        if (Interlocked.Increment(ref _trackedLeaseCount) > _maxTrackedLeases)
        {
            Interlocked.Decrement(ref _trackedLeaseCount);
            Interlocked.Increment(ref _droppedLeaseTimings);
            return;
        }

        if (!_leases.TryAdd(lease, new LeaseTiming(receivedTick)))
        {
            Interlocked.Decrement(ref _trackedLeaseCount);
        }
    }

    private void SweepStaleLeases()
    {
        if (_leases.IsEmpty)
        {
            return;
        }

        var nowTick = Environment.TickCount64;
        foreach (var (lease, timing) in _leases)
        {
            if (nowTick - timing.ReceivedTick >= LeaseSweepAgeMs && _leases.TryRemove(lease, out _))
            {
                Interlocked.Decrement(ref _trackedLeaseCount);
            }
        }
    }
}
