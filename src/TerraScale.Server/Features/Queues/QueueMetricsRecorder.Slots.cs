using System.Globalization;
using System.Runtime.CompilerServices;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueMetricsRecorder
{
    public void RemoveQueue(string databaseKey, string queue)
    {
        if (_slots.TryRemove(new QueueSlotKey(databaseKey, queue), out var slot))
        {
            Interlocked.Decrement(ref _trackedQueueCount);
            FlushSlotToCompleted(slot);
        }
    }

    public void RemoveDatabase(string databaseKey)
    {
        foreach (var key in _slots.Keys)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal)
                && _slots.TryRemove(key, out var slot))
            {
                Interlocked.Decrement(ref _trackedQueueCount);
                FlushSlotToCompleted(slot);
            }
        }
    }

    public void RecordDatabaseDelete(string databaseKey, long deletedAtMs = 0)
    {
        var ts = deletedAtMs > 0 ? deletedAtMs : NowMs();
        if (deletedAtMs <= 0)
        {
            foreach (var (key, slot) in _slots)
            {
                if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
                {
                    var seen = Math.Max(Volatile.Read(ref slot.AliveAtMs), Volatile.Read(ref slot.GaugeObservedAtMs));
                    if (seen > ts)
                    {
                        ts = seen;
                    }
                }
            }
        }

        RecordTombstone(new QueueSlotKey(databaseKey, DatabaseTombstoneQueue), ts);
        RemoveDatabase(databaseKey);
    }

    public void RecordRemoteDelete(string databaseKey, string queue, long deletedAtMs)
    {
        var ts = deletedAtMs > 0 ? deletedAtMs : NowMs();
        var key = new QueueSlotKey(databaseKey, queue);
        RecordTombstone(key, ts);
        if (_slots.TryGetValue(key, out var slot)
            && Volatile.Read(ref slot.AliveAtMs) <= ts
            && Volatile.Read(ref slot.GaugeObservedAtMs) <= ts
            && _slots.TryRemove(key, out var removed))
        {
            Interlocked.Decrement(ref _trackedQueueCount);
            FlushSlotToCompleted(removed);
        }
    }

    private void RecordDelete(string databaseKey, TerraScale.Engine.QueueDeleted deleted)
    {
        var nowMs = NowMs();
        var deletedAtMs = nowMs;
        if (TryResolveSlot(databaseKey, deleted.Name, out var slot))
        {
            deletedAtMs = Math.Max(nowMs, Math.Max(Volatile.Read(ref slot.AliveAtMs), Volatile.Read(ref slot.GaugeObservedAtMs)));
            var bucket = EnterBucket(slot, FloorMinute(deletedAtMs));
            try
            {
                if (deleted.DeletedMessages > 0)
                {
                    Interlocked.Add(ref bucket.Purged, deleted.DeletedMessages);
                }

                UpdateMax(ref bucket.DeletedAtMs, deletedAtMs);
                WriteGauge(slot, bucket, 0, 0, 0, 0, -1, -1, deletedAtMs, 0, -1, 0, 0);
            }
            finally
            {
                Interlocked.Decrement(ref bucket.InFlightWriters);
            }
        }

        RecordTombstone(new QueueSlotKey(databaseKey, deleted.Name), deletedAtMs);
        RemoveQueue(databaseKey, deleted.Name);
    }

    private bool TryResolveSlot(string databaseKey, string queue, out QueueSlot slot)
    {
        var key = new QueueSlotKey(databaseKey, queue);
        if (_slots.TryGetValue(key, out slot!))
        {
            return true;
        }

        if (!TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var database))
        {
            slot = null!;
            return false;
        }

        if (Volatile.Read(ref _trackedQueueCount) < _maxTrackedQueues)
        {
            var created = new QueueSlot(databaseKey, projectId, database, queue, isOther: false);
            if (_slots.TryAdd(key, created))
            {
                var count = Interlocked.Increment(ref _trackedQueueCount);
                if (count <= _maxTrackedQueues)
                {
                    slot = created;
                    return true;
                }

                if (_slots.TryRemove(key, out _))
                {
                    Interlocked.Decrement(ref _trackedQueueCount);
                }
            }
            else if (_slots.TryGetValue(key, out slot!))
            {
                return true;
            }
        }

        Interlocked.Increment(ref _overflowEvents);
        return TryResolveOtherSlot(projectId, out slot);
    }

    private bool TryResolveOtherSlot(string projectId, out QueueSlot slot)
    {
        if (_otherSlots.TryGetValue(projectId, out slot!))
        {
            return true;
        }

        if (Interlocked.Increment(ref _otherProjectCount) > _maxOtherProjects)
        {
            Interlocked.Decrement(ref _otherProjectCount);
            slot = null!;
            return false;
        }

        var created = new QueueSlot(string.Empty, projectId, OtherDatabaseName, OtherQueueName, isOther: true);
        if (_otherSlots.TryAdd(projectId, created))
        {
            slot = created;
            return true;
        }

        Interlocked.Decrement(ref _otherProjectCount);
        slot = _otherSlots[projectId];
        return true;
    }

    private bool TryResolveByProjectDatabase(string projectId, string database, string queue, out QueueSlot slot)
    {
        if (string.Equals(queue, OtherQueueName, StringComparison.Ordinal) && string.Equals(database, OtherDatabaseName, StringComparison.Ordinal))
        {
            return TryResolveOtherSlot(projectId, out slot);
        }

        return TryResolveSlot($"p_{projectId}_{database}", queue, out slot);
    }

    private QueueBucket EnterBucket(QueueSlot slot, long minuteEpoch)
    {
        while (true)
        {
            var current = Volatile.Read(ref slot.Current);
            if (current is not null && current.MinuteEpoch == minuteEpoch && Volatile.Read(ref current.Retired) == 0)
            {
                Interlocked.Increment(ref current.InFlightWriters);
                if (Volatile.Read(ref current.Retired) == 0)
                {
                    return current;
                }

                Interlocked.Decrement(ref current.InFlightWriters);
                continue;
            }

            var next = new QueueBucket(minuteEpoch);
            Interlocked.Increment(ref next.InFlightWriters);
            if (Interlocked.CompareExchange(ref slot.Current, next, current) == current)
            {
                if (current is not null)
                {
                    Volatile.Write(ref current.Retired, 1);
                    _completed.Enqueue(new CompletedBucket(slot, current));
                }

                return next;
            }

            Interlocked.Decrement(ref next.InFlightWriters);
        }
    }

    private void DrainSlotCurrent(QueueSlot slot, Dictionary<QueueBucketKey, QueueBucketValues> merged)
    {
        var current = Interlocked.Exchange(ref slot.Current, null);
        if (current is null)
        {
            return;
        }

        Volatile.Write(ref current.Retired, 1);
        WaitForWriters(current);
        MergeInto(merged, slot, current);
    }

    private void FlushSlotToCompleted(QueueSlot slot)
    {
        var current = Interlocked.Exchange(ref slot.Current, null);
        if (current is not null)
        {
            Volatile.Write(ref current.Retired, 1);
            _completed.Enqueue(new CompletedBucket(slot, current));
        }
    }

    private void AppendSlotLive(QueueSlot slot, long startEpoch, long endEpoch, List<QueueBucketDelta> target)
    {
        var current = Volatile.Read(ref slot.Current);
        if (current is null)
        {
            return;
        }

        var epoch = current.MinuteEpoch;
        if (epoch < startEpoch || epoch >= endEpoch)
        {
            return;
        }

        var values = Extract(current);
        if (!values.IsEmpty)
        {
            target.Add(new QueueBucketDelta(new QueueBucketKey(epoch, slot.ProjectId, slot.Database, slot.Queue, _config.Region), values));
        }
    }

    private void MergeInto(Dictionary<QueueBucketKey, QueueBucketValues> merged, QueueSlot slot, QueueBucket bucket)
    {
        var values = Extract(bucket);
        if (values.IsEmpty)
        {
            return;
        }

        var key = new QueueBucketKey(bucket.MinuteEpoch, slot.ProjectId, slot.Database, slot.Queue, _config.Region);
        if (!merged.TryGetValue(key, out var existing))
        {
            merged[key] = values;
            return;
        }

        existing.Add(values);
    }

    private static QueueBucketValues Extract(QueueBucket bucket)
    {
        var values = new QueueBucketValues
        {
            Sent = Interlocked.Read(ref bucket.Sent),
            Received = Interlocked.Read(ref bucket.Received),
            Acknowledged = Interlocked.Read(ref bucket.Acknowledged),
            Retried = Interlocked.Read(ref bucket.Retried),
            LeasesExpired = Interlocked.Read(ref bucket.LeasesExpired),
            DeadLettered = Interlocked.Read(ref bucket.DeadLettered),
            Replayed = Interlocked.Read(ref bucket.Replayed),
            Purged = Interlocked.Read(ref bucket.Purged),
            BytesSent = Interlocked.Read(ref bucket.BytesSent),
            WaitMaxMs = Interlocked.Read(ref bucket.WaitMaxMs),
            ProcessMaxMs = Interlocked.Read(ref bucket.ProcessMaxMs),
            HasGauge = Volatile.Read(ref bucket.HasGauge) != 0,
            Ready = Volatile.Read(ref bucket.Ready),
            Delayed = Volatile.Read(ref bucket.Delayed),
            InFlight = Volatile.Read(ref bucket.InFlight),
            Dead = Volatile.Read(ref bucket.Dead),
            OldestReadyAgeMs = Volatile.Read(ref bucket.OldestReadyAgeMs) is var age and >= 0 ? age : null,
            LastReceivedAtMs = Volatile.Read(ref bucket.LastReceivedAtMs) is var last and >= 0 ? last : null,
            ObservedAtMs = Volatile.Read(ref bucket.ObservedAtMs),
            ExpiredLeases = Volatile.Read(ref bucket.ExpiredLeases),
            OldestExpiredLeaseAtMs = Volatile.Read(ref bucket.OldestExpiredLeaseAtMs) is var exp and >= 0 ? exp : null,
            MaxAttempts = Volatile.Read(ref bucket.MaxAttempts),
            VisibilitySeconds = Volatile.Read(ref bucket.VisibilitySeconds),
            AliveAtMs = Volatile.Read(ref bucket.AliveAtMs),
            DeletedAtMs = Volatile.Read(ref bucket.DeletedAtMs),
        };
        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            values.WaitHist[i] = Interlocked.Read(ref bucket.WaitHist[i]);
            values.ProcessHist[i] = Interlocked.Read(ref bucket.ProcessHist[i]);
        }

        return values;
    }

    private static void CopyInto(QueueBucketValues source, QueueBucket target)
    {
        target.Sent = source.Sent;
        target.Received = source.Received;
        target.Acknowledged = source.Acknowledged;
        target.Retried = source.Retried;
        target.LeasesExpired = source.LeasesExpired;
        target.DeadLettered = source.DeadLettered;
        target.Replayed = source.Replayed;
        target.Purged = source.Purged;
        target.BytesSent = source.BytesSent;
        target.WaitMaxMs = source.WaitMaxMs;
        target.ProcessMaxMs = source.ProcessMaxMs;
        target.HasGauge = source.HasGauge ? 1 : 0;
        target.Ready = source.Ready;
        target.Delayed = source.Delayed;
        target.InFlight = source.InFlight;
        target.Dead = source.Dead;
        target.OldestReadyAgeMs = source.OldestReadyAgeMs ?? -1;
        target.LastReceivedAtMs = source.LastReceivedAtMs ?? -1;
        target.ObservedAtMs = source.ObservedAtMs;
        target.ExpiredLeases = source.ExpiredLeases;
        target.OldestExpiredLeaseAtMs = source.OldestExpiredLeaseAtMs ?? -1;
        target.MaxAttempts = source.MaxAttempts;
        target.VisibilitySeconds = source.VisibilitySeconds;
        target.AliveAtMs = source.AliveAtMs;
        target.DeletedAtMs = source.DeletedAtMs;
        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            target.WaitHist[i] = source.WaitHist[i];
            target.ProcessHist[i] = source.ProcessHist[i];
        }
    }

    private static void WriteGauge(
        QueueSlot slot,
        QueueBucket bucket,
        long ready,
        long delayed,
        long inFlight,
        long dead,
        long oldestAgeMs,
        long lastReceivedAtMs,
        long observedAtMs,
        long expiredLeases,
        long oldestExpiredLeaseAtMs,
        int maxAttempts,
        int visibilitySeconds)
    {
        var monotonicObserved = Math.Max(observedAtMs, Volatile.Read(ref slot.GaugeObservedAtMs));
        Volatile.Write(ref slot.GaugeReady, ready);
        Volatile.Write(ref slot.GaugeDelayed, delayed);
        Volatile.Write(ref slot.GaugeInFlight, inFlight);
        Volatile.Write(ref slot.GaugeDead, dead);
        Volatile.Write(ref slot.GaugeOldestReadyAgeMs, oldestAgeMs);
        Volatile.Write(ref slot.GaugeExpiredLeases, expiredLeases);
        Volatile.Write(ref slot.GaugeOldestExpiredLeaseAtMs, oldestExpiredLeaseAtMs);
        Volatile.Write(ref slot.GaugeMaxAttempts, maxAttempts);
        Volatile.Write(ref slot.GaugeVisibilitySeconds, visibilitySeconds);
        if (lastReceivedAtMs >= 0)
        {
            Volatile.Write(ref slot.GaugeLastReceivedAtMs, lastReceivedAtMs);
        }
        Volatile.Write(ref slot.GaugeObservedAtMs, monotonicObserved);

        Volatile.Write(ref bucket.HasGauge, 1);
        Volatile.Write(ref bucket.Ready, ready);
        Volatile.Write(ref bucket.Delayed, delayed);
        Volatile.Write(ref bucket.InFlight, inFlight);
        Volatile.Write(ref bucket.Dead, dead);
        Volatile.Write(ref bucket.OldestReadyAgeMs, oldestAgeMs);
        Volatile.Write(ref bucket.ExpiredLeases, expiredLeases);
        Volatile.Write(ref bucket.OldestExpiredLeaseAtMs, oldestExpiredLeaseAtMs);
        Volatile.Write(ref bucket.MaxAttempts, maxAttempts);
        Volatile.Write(ref bucket.VisibilitySeconds, visibilitySeconds);
        if (lastReceivedAtMs >= 0)
        {
            Volatile.Write(ref bucket.LastReceivedAtMs, lastReceivedAtMs);
        }
        else
        {
            Volatile.Write(ref bucket.LastReceivedAtMs, Volatile.Read(ref slot.GaugeLastReceivedAtMs));
        }
        Volatile.Write(ref bucket.ObservedAtMs, monotonicObserved);
    }

    private void MarkAlive(QueueSlot slot, QueueBucket bucket, long nowMs)
    {
        var alive = nowMs;
        var key = new QueueSlotKey(slot.DatabaseKey, slot.Queue);
        if (_recentTombstones.TryGetValue(key, out var queueTomb) && queueTomb >= alive)
        {
            alive = queueTomb + 1;
        }

        if (_recentTombstones.TryGetValue(new QueueSlotKey(slot.DatabaseKey, DatabaseTombstoneQueue), out var dbTomb) && dbTomb >= alive)
        {
            alive = dbTomb + 1;
        }

        UpdateMax(ref slot.AliveAtMs, alive);
        UpdateMax(ref bucket.AliveAtMs, alive);
    }

    private void RecordTombstone(QueueSlotKey key, long deletedAtMs)
    {
        _pendingTombstones.AddOrUpdate(key, static (_, next) => next, static (_, prev, next) => Math.Max(prev, next), deletedAtMs);
        if (_recentTombstones.Count >= MaxTombstones)
        {
            var cutoff = NowMs() - 10_000;
            foreach (var pair in _recentTombstones)
            {
                if (pair.Value < cutoff && !_pendingTombstones.ContainsKey(pair.Key))
                {
                    _recentTombstones.TryRemove(pair);
                }
            }
        }

        _recentTombstones.AddOrUpdate(key, static (_, next) => next, static (_, prev, next) => Math.Max(prev, next), deletedAtMs);
    }

    private void DrainPendingTombstones(Dictionary<QueueBucketKey, QueueBucketValues> merged)
    {
        foreach (var pair in _pendingTombstones)
        {
            if (!_pendingTombstones.TryRemove(pair))
            {
                continue;
            }

            if (!TieredStorageService.TryParseDatabaseKey(pair.Key.DatabaseKey, out var projectId, out var database))
            {
                continue;
            }

            var values = new QueueBucketValues
            {
                DeletedAtMs = pair.Value,
            };
            var key = new QueueBucketKey(FloorMinute(pair.Value), projectId, database, pair.Key.Queue, _config.Region);
            if (!merged.TryGetValue(key, out var existing))
            {
                merged[key] = values;
            }
            else
            {
                existing.MergeGauge(values);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordHistogram(ref QueueHistogramData hist, ref long maxField, long valueMs)
    {
        var idx = QueueHistogram.IndexFor(valueMs);
        Interlocked.Increment(ref hist[idx]);
        if (valueMs > 0)
        {
            UpdateMax(ref maxField, valueMs);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateMax(ref long location, long value)
    {
        var current = Volatile.Read(ref location);
        while (value > current)
        {
            var prev = Interlocked.CompareExchange(ref location, value, current);
            if (prev == current)
            {
                return;
            }

            current = prev;
        }
    }

    private static void WaitForWriters(QueueBucket bucket)
    {
        var spin = new SpinWait();
        while (Volatile.Read(ref bucket.InFlightWriters) > 0)
        {
            spin.SpinOnce();
        }
    }

    private static bool Matches(QueueSlot slot, string projectId, string? database, string? queue) =>
        string.Equals(slot.ProjectId, projectId, StringComparison.Ordinal)
        && (database is null || string.Equals(slot.Database, database, StringComparison.Ordinal))
        && (queue is null || string.Equals(slot.Queue, queue, StringComparison.Ordinal));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long NowMs()
    {
        if (!_isSystemTime)
        {
            return _time.GetUtcNow().ToUnixTimeMilliseconds();
        }

        var tick = Environment.TickCount64;
        var cachedTick = Volatile.Read(ref _cachedTick);
        var cachedUtcMs = Volatile.Read(ref _cachedUtcMs);
        if (cachedTick != long.MinValue && tick >= cachedTick && unchecked((ulong)(tick - cachedTick)) < MinuteCacheWindowMs && Volatile.Read(ref _cachedTick) == cachedTick)
        {
            return cachedUtcMs + (tick - cachedTick);
        }

        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        Volatile.Write(ref _cachedUtcMs, nowMs);
        Volatile.Write(ref _cachedTick, tick);
        return nowMs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long FloorMinute(long utcMs)
    {
        var seconds = utcMs / 1000;
        return seconds - (((seconds % 60) + 60) % 60);
    }

    private static int ParseLimit(string name, int fallback, int min)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return raw is { Length: > 0 } && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(min, parsed)
            : fallback;
    }

    private readonly record struct QueueSlotKey(string DatabaseKey, string Queue);

    private readonly record struct LeaseTiming(long ReceivedTick);

    private readonly record struct CompletedBucket(QueueSlot Slot, QueueBucket Bucket);

    private sealed class QueueSlot(string databaseKey, string projectId, string database, string queue, bool isOther)
    {
        public readonly string DatabaseKey = databaseKey;
        public readonly string ProjectId = projectId;
        public readonly string Database = database;
        public readonly string Queue = queue;
        public readonly bool IsOther = isOther;
        public QueueBucket? Current;
        public long LastActivityMs;
        public long LastGaugeRefreshMs;
        public long GaugeReady;
        public long GaugeDelayed;
        public long GaugeInFlight;
        public long GaugeDead;
        public long GaugeOldestReadyAgeMs = -1;
        public long GaugeLastReceivedAtMs = -1;
        public long GaugeObservedAtMs;
        public long GaugeExpiredLeases;
        public long GaugeOldestExpiredLeaseAtMs = -1;
        public int GaugeMaxAttempts;
        public int GaugeVisibilitySeconds;
        public long AliveAtMs;
    }

    private sealed class QueueBucket(long minuteEpoch)
    {
        public readonly long MinuteEpoch = minuteEpoch;
        public int Retired;
        public int InFlightWriters;
        public long Sent;
        public long Received;
        public long Acknowledged;
        public long Retried;
        public long LeasesExpired;
        public long DeadLettered;
        public long Replayed;
        public long Purged;
        public long BytesSent;
        public long WaitMaxMs;
        public long ProcessMaxMs;
        public QueueHistogramData WaitHist;
        public QueueHistogramData ProcessHist;
        public int HasGauge;
        public long Ready;
        public long Delayed;
        public long InFlight;
        public long Dead;
        public long OldestReadyAgeMs = -1;
        public long LastReceivedAtMs = -1;
        public long ObservedAtMs;
        public long ExpiredLeases;
        public long OldestExpiredLeaseAtMs = -1;
        public int MaxAttempts;
        public int VisibilitySeconds;
        public long AliveAtMs;
        public long DeletedAtMs;
    }

    public void RecordTransactionAck(string databaseKey, string queue, string lease)
    {
        if (!_enabled || !TryResolveSlot(databaseKey, queue, out var slot))
        {
            return;
        }

        var nowMs = NowMs();
        var nowTick = Environment.TickCount64;
        Volatile.Write(ref slot.LastActivityMs, nowMs);
        var bucket = EnterBucket(slot, FloorMinute(nowMs));
        try
        {
            MarkAlive(slot, bucket, nowMs);
            Interlocked.Increment(ref bucket.Acknowledged);
            if (_leases.TryRemove(lease, out var timing))
            {
                Interlocked.Decrement(ref _trackedLeaseCount);
                var processMs = Math.Max(0, nowTick - timing.ReceivedTick);
                Interlocked.Increment(ref bucket.ProcessHist[QueueHistogram.IndexFor(processMs)]);
                UpdateMax(ref bucket.ProcessMaxMs, processMs);
            }
        }
        finally
        {
            Interlocked.Decrement(ref bucket.InFlightWriters);
        }
    }
}

public readonly record struct QueueSlotTarget(string DatabaseKey, string Queue, long LastGaugeRefreshMs);