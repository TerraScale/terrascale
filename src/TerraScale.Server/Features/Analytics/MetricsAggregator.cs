using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TerraScale.Server.Features.Analytics;

public sealed class MetricsAggregator(AnalyticsConfig config, TimeProvider timeProvider)
{
    private const long StaleAfterSeconds = 120;
    private const long MinuteCacheWindowMs = 250;
    private static readonly int ShardCount = Math.Min(16, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, Environment.ProcessorCount)));
    private static readonly int ShardMask = ShardCount - 1;

    private readonly bool _isSystemTime = ReferenceEquals(timeProvider, TimeProvider.System);
    private readonly ConcurrentDictionary<MetricBucketKey, Bucket> _buckets = new();
    private readonly Lock _pendingGate = new();
    private Dictionary<string, Dictionary<string, List<Bucket>>> _pending = new(StringComparer.Ordinal);
    private long _lastSweep;
    private bool _drainedStale;
    private readonly ConcurrentDictionary<BillableKey, BillableCounter> _billable = new();
    private List<BillableCounter> _pendingBilling = [];
    private int _pendingBillingCount;
    private int _billingSweepMonth;
    private readonly ConcurrentDictionary<string, byte> _remoteRollups = new(StringComparer.Ordinal);
    private readonly Lock _listenerLock = new();
    private Action<string>[] _listeners = [];
    private long _bucketCount;
    private long _droppedRecords;
    private readonly PaddedCounter[] _recordedRequestsShards = new PaddedCounter[ShardCount];
    private long _cachedMinuteTick = long.MinValue;
    private long _cachedMinuteEpoch;
    private BillingMonth? _period;

    public bool HasPendingBillable => Volatile.Read(ref _pendingBillingCount) > 0;
    public int MaxInflightBuckets => config.MaxInflightBuckets;
    public string Region => config.Region;
    public long ActiveBuckets => Interlocked.Read(ref _bucketCount);
    public long DroppedRecords => Interlocked.Read(ref _droppedRecords);
    public long RecordedRequests => SumRecordedRequests();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CurrentShard() => Thread.GetCurrentProcessorId() & ShardMask;

    private long SumRecordedRequests()
    {
        var total = 0L;
        for (var i = 0; i < _recordedRequestsShards.Length; i++) { total += Interlocked.Read(ref _recordedRequestsShards[i].Value); }
        return total;
    }

    public void Record(
        string projectId,
        string? database,
        string endpointGroup,
        string region,
        int statusCode,
        long latencyUs,
        long bytesIn,
        long bytesOut,
        long rowsRead = 0,
        long rowsWritten = 0,
        long operations = 1,
        string? ownerId = null)
    {
        var minute = CurrentMinuteEpoch();
        var key = new MetricBucketKey(minute, projectId, database ?? string.Empty, endpointGroup, region);
        Record(key, 1, statusCode, latencyUs, bytesIn, bytesOut,
            new OriginUsage(operations, rowsRead, rowsWritten, 0, bytesIn, bytesOut) { OwnerId = ownerId });
    }

    private long CurrentMinuteEpoch()
    {
        if (!_isSystemTime)
        {
            return AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        }

        var tick = Environment.TickCount64;
        var cachedTick = Volatile.Read(ref _cachedMinuteTick);
        if (cachedTick != long.MinValue && unchecked((ulong)(tick - cachedTick)) < MinuteCacheWindowMs)
        {
            return Volatile.Read(ref _cachedMinuteEpoch);
        }

        var minute = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        Volatile.Write(ref _cachedMinuteEpoch, minute);
        Volatile.Write(ref _cachedMinuteTick, tick);
        return minute;
    }

    internal void Record(in MetricBucketKey key, long requests, int statusCode, long latencyUs, long bytesIn, long bytesOut, OriginUsage usage)
    {
        var timed = latencyUs >= 0 && key.EndpointGroup != EndpointGroups.Realtime;
        var elapsed = Math.Max(0, latencyUs);
        var shardIndex = CurrentShard();
        while (Resolve(key) is { } bucket)
        {
            if (Volatile.Read(ref bucket.Retired) != 0) { continue; }
            ref var shard = ref bucket.Shards[shardIndex];
            Interlocked.Increment(ref shard.InFlight);
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                Interlocked.Decrement(ref shard.InFlight);
                continue;
            }

            try
            {
                Interlocked.Add(ref shard.Requests, requests);
                if (statusCode is >= 200 and < 300 or StatusCodes.Status304NotModified) { Interlocked.Add(ref shard.Status2xx, requests); }
                else if (statusCode == StatusCodes.Status499ClientClosedRequest) { Interlocked.Add(ref shard.ClientClosed, requests); }
                else if (statusCode is >= 400 and < 500) { Interlocked.Add(ref shard.Status4xx, requests); }
                else if (statusCode >= 500) { Interlocked.Add(ref shard.Status5xx, requests); }
                if (bytesIn > 0) { Interlocked.Add(ref shard.BytesIn, bytesIn); }
                if (bytesOut > 0) { Interlocked.Add(ref shard.BytesOut, bytesOut); }
                if (timed)
                {
                    if (elapsed > 0)
                    {
                        Interlocked.Add(ref shard.LatencySumUs, elapsed);
                        UpdateMax(ref shard.MaxLatencyUs, elapsed);
                    }

                    Interlocked.Increment(ref bucket.Histogram[(shardIndex * MetricTotals.HistogramBuckets) + LatencyHistogram.IndexFor(elapsed)]);
                }

                EnqueuePendingBucket(bucket);
            }
            finally
            {
                Interlocked.Decrement(ref shard.InFlight);
            }

            CountBillable(bucket.Billing, usage, shardIndex);
            Interlocked.Add(ref _recordedRequestsShards[shardIndex].Value, requests);
            return;
        }

        CountBillable(BillingFor(key), usage, shardIndex);
        Interlocked.Add(ref _droppedRecords, requests);
    }

    public void Record(MetricDelta delta)
    {
        ArgumentNullException.ThrowIfNull(delta.Totals);
        Merge(delta, restoring: false);
    }

    private void Merge(MetricDelta delta, bool restoring)
    {
        var shardIndex = CurrentShard();
        var histOffset = shardIndex * MetricTotals.HistogramBuckets;
        while (Resolve(delta.Key) is { } bucket)
        {
            if (Volatile.Read(ref bucket.Retired) != 0) { continue; }
            ref var shard = ref bucket.Shards[shardIndex];
            Interlocked.Increment(ref shard.InFlight);
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                Interlocked.Decrement(ref shard.InFlight);
                continue;
            }

            try
            {
                var totals = delta.Totals;
                if (totals.Requests != 0) { Interlocked.Add(ref shard.Requests, totals.Requests); }
                if (totals.Status2xx != 0) { Interlocked.Add(ref shard.Status2xx, totals.Status2xx); }
                if (totals.Status4xx != 0) { Interlocked.Add(ref shard.Status4xx, totals.Status4xx); }
                if (totals.Status5xx != 0) { Interlocked.Add(ref shard.Status5xx, totals.Status5xx); }
                if (totals.ClientClosed != 0) { Interlocked.Add(ref shard.ClientClosed, totals.ClientClosed); }
                if (totals.BytesIn != 0) { Interlocked.Add(ref shard.BytesIn, totals.BytesIn); }
                if (totals.BytesOut != 0) { Interlocked.Add(ref shard.BytesOut, totals.BytesOut); }
                if (totals.LatencySumUs != 0) { Interlocked.Add(ref shard.LatencySumUs, totals.LatencySumUs); }
                if (totals.MaxLatencyUs > 0) { UpdateMax(ref shard.MaxLatencyUs, totals.MaxLatencyUs); }
                for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
                {
                    var count = totals.Histogram[i];
                    if (count != 0) { Interlocked.Add(ref bucket.Histogram[histOffset + i], count); }
                }

                EnqueuePendingBucket(bucket);
            }
            finally
            {
                Interlocked.Decrement(ref shard.InFlight);
            }

            if (!restoring)
            {
                CountBillable(bucket.Billing, UsageOf(delta), shardIndex);
                Interlocked.Add(ref _recordedRequestsShards[shardIndex].Value, delta.Totals.Requests);
            }

            return;
        }

        if (!restoring) { CountBillable(BillingFor(delta.Key), UsageOf(delta), shardIndex); }
        Interlocked.Add(ref _droppedRecords, delta.Totals.Requests);
    }

    private static OriginUsage UsageOf(MetricDelta delta) =>
        new(delta.Totals.Requests, 0, 0, 0, delta.Totals.BytesIn, delta.Totals.BytesOut);

    private void EnqueuePendingBucket(Bucket bucket)
    {
        if (Volatile.Read(ref bucket.Queued) != 0 || Interlocked.Exchange(ref bucket.Queued, 1) != 0)
        {
            return;
        }

        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(bucket.Key.ProjectId, out var byDatabase))
            {
                _pending[bucket.Key.ProjectId] = byDatabase = new(StringComparer.Ordinal);
            }

            if (!byDatabase.TryGetValue(bucket.Key.Database, out var list))
            {
                byDatabase[bucket.Key.Database] = list = [];
            }

            list.Add(bucket);
        }
    }

    private static void UpdateMax(ref long target, long candidate)
    {
        var current = Volatile.Read(ref target);
        while (candidate > current)
        {
            var prev = Interlocked.CompareExchange(ref target, candidate, current);
            if (prev == current)
            {
                return;
            }

            current = prev;
        }
    }

    public IReadOnlyList<BillableDelta> DrainBillable()
    {
        var now = timeProvider.GetUtcNow();
        var month = now.Year * 12 + now.Month;
        List<BillableCounter> pending;
        bool sweep;
        lock (_pendingGate)
        {
            sweep = _billingSweepMonth != month;
            if (_pendingBilling.Count == 0 && !sweep) { return []; }
            _billingSweepMonth = month;
            pending = _pendingBilling;
            _pendingBilling = [];
            Volatile.Write(ref _pendingBillingCount, 0);
        }

        if (sweep)
        {
            var expired = AnalyticsStore.BillingPeriod(now.AddMonths(-1).ToUnixTimeSeconds());
            foreach (var pair in _billable)
            {
                if (string.CompareOrdinal(pair.Key.Period, expired) < 0) { _billable.TryRemove(pair); }
            }
        }

        var drained = new List<BillableDelta>(pending.Count);
        foreach (var counter in pending)
        {
            Interlocked.Exchange(ref counter.Queued, 0);
            var usage = counter.Drain();
            if (usage != default)
            {
                drained.Add(new BillableDelta(counter.Key.ProjectId, counter.Key.Period, usage with { OwnerId = counter.OwnerId }));
            }
        }

        return drained;
    }

    public void RestoreBillable(IReadOnlyList<BillableDelta> deltas)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        var shardIndex = CurrentShard();
        for (var i = 0; i < deltas.Count; i++)
        {
            var key = new BillableKey(deltas[i].ProjectId, deltas[i].Period);
            CountBillable(_billable.GetOrAdd(key, static k => new BillableCounter(k)), deltas[i].Usage, shardIndex);
        }
    }

    private BillableCounter? BillingFor(MetricBucketKey key) => EndpointGroups.IsBillable(key.EndpointGroup)
        ? _billable.GetOrAdd(new BillableKey(key.ProjectId, PeriodOf(key.MinuteEpoch)), static k => new BillableCounter(k))
        : null;

    private void CountBillable(BillableCounter? counter, OriginUsage usage, int shardIndex)
    {
        if (counter is null || usage == default) { return; }
        counter.Add(usage, shardIndex);
        if (Volatile.Read(ref counter.Queued) == 0 && Interlocked.Exchange(ref counter.Queued, 1) == 0)
        {
            lock (_pendingGate)
            {
                _pendingBilling.Add(counter);
                Volatile.Write(ref _pendingBillingCount, _pendingBilling.Count);
            }
        }
    }

    private string PeriodOf(long minuteEpoch)
    {
        var cached = Volatile.Read(ref _period);
        if (cached is not null && minuteEpoch >= cached.From && minuteEpoch < cached.To)
        {
            return cached.Period;
        }

        var instant = DateTimeOffset.FromUnixTimeSeconds(minuteEpoch);
        var start = new DateTimeOffset(instant.Year, instant.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var fresh = new BillingMonth(start.ToUnixTimeSeconds(), start.AddMonths(1).ToUnixTimeSeconds(), AnalyticsStore.BillingPeriod(minuteEpoch));
        Volatile.Write(ref _period, fresh);
        return fresh.Period;
    }

    public IReadOnlyList<MetricDelta> DrainDeltas()
    {
        Dictionary<string, Dictionary<string, List<Bucket>>> pending;
        var minute = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        var cutoff = minute - StaleAfterSeconds;
        bool sweep;
        lock (_pendingGate)
        {
            sweep = minute != _lastSweep || _drainedStale;
            if (_pending.Count == 0 && !sweep) { return []; }
            _lastSweep = minute;
            _drainedStale = false;
            pending = _pending;
            _pending = new(StringComparer.Ordinal);
        }

        if (sweep) { Sweep(cutoff); }
        var totalPending = 0;
        foreach (var byDatabase in pending.Values)
        {
            foreach (var list in byDatabase.Values)
            {
                totalPending += list.Count;
            }
        }

        var stale = false;
        var drained = new List<MetricDelta>(totalPending);
        foreach (var byDatabase in pending.Values)
        {
            foreach (var buckets in byDatabase.Values)
            {
                foreach (var bucket in buckets)
                {
                    Interlocked.Exchange(ref bucket.Queued, 0);
                    if (bucket.DrainTotals() is { } totals)
                    {
                        drained.Add(new MetricDelta(bucket.Key, totals));
                    }

                    stale |= bucket.Key.MinuteEpoch < cutoff;
                }
            }
        }

        if (stale)
        {
            lock (_pendingGate) { _drainedStale = true; }
        }

        return drained;
    }

    private void Sweep(long cutoff)
    {
        foreach (var (key, bucket) in _buckets)
        {
            if (key.MinuteEpoch >= cutoff
                || Volatile.Read(ref bucket.Queued) != 0
                || bucket.HasInFlight()
                || !bucket.IsEmpty())
            {
                continue;
            }

            if (Interlocked.CompareExchange(ref bucket.Retired, 1, 0) != 0)
            {
                continue;
            }

            if (!bucket.HasInFlight()
                && Volatile.Read(ref bucket.Queued) == 0
                && bucket.IsEmpty()
                && _buckets.TryRemove(new KeyValuePair<MetricBucketKey, Bucket>(key, bucket)))
            {
                Interlocked.Decrement(ref _bucketCount);
            }
            else
            {
                Volatile.Write(ref bucket.Retired, 0);
            }
        }
    }

    public void Restore(IReadOnlyList<MetricDelta> deltas)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        for (var i = 0; i < deltas.Count; i++)
        {
            Merge(deltas[i], restoring: true);
        }
    }

    public IReadOnlyList<MetricDelta> SnapshotLiveDeltas(string projectId, string? database, long fromEpoch, long toEpoch)
    {
        Bucket[] buckets;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(projectId, out var byDatabase)) { return []; }
            if (database is not null)
            {
                if (!byDatabase.TryGetValue(database, out var list) || list.Count == 0) { return []; }
                buckets = [.. list];
            }
            else
            {
                var count = 0;
                foreach (var list in byDatabase.Values)
                {
                    count += list.Count;
                }

                if (count == 0) { return []; }
                buckets = new Bucket[count];
                var offset = 0;
                foreach (var list in byDatabase.Values)
                {
                    list.CopyTo(buckets, offset);
                    offset += list.Count;
                }
            }
        }

        var snapshot = new List<MetricDelta>(buckets.Length);
        foreach (var bucket in buckets)
        {
            var key = bucket.Key;
            if (key.MinuteEpoch < fromEpoch || key.MinuteEpoch >= toEpoch)
            {
                continue;
            }

            if (bucket.SnapshotTotals() is { } copy)
            {
                snapshot.Add(new MetricDelta(key, copy));
            }
        }

        return snapshot;
    }

    public void AccumulateLiveDatabaseTraffic(
        string projectId,
        IReadOnlySet<string> databaseNames,
        long fromEpoch,
        long toEpoch,
        Dictionary<string, DatabaseTrafficSummary> totals)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(databaseNames);
        ArgumentNullException.ThrowIfNull(totals);
        if (databaseNames.Count == 0)
        {
            return;
        }

        List<Bucket>? selected = null;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(projectId, out var byDatabase))
            {
                return;
            }

            foreach (var database in databaseNames)
            {
                if (byDatabase.TryGetValue(database, out var list) && list.Count > 0)
                {
                    selected ??= new List<Bucket>(list.Count);
                    selected.AddRange(list);
                }
            }
        }

        if (selected is null) { return; }
        for (var i = 0; i < selected.Count; i++)
        {
            var bucket = selected[i];
            var key = bucket.Key;
            if (key.MinuteEpoch < fromEpoch || key.MinuteEpoch >= toEpoch) { continue; }
            var (requests, errors) = bucket.SnapshotTraffic();
            if (requests == 0 && errors == 0) { continue; }
            var existing = totals.GetValueOrDefault(key.Database);
            totals[key.Database] = new DatabaseTrafficSummary(existing.Requests + requests, existing.Errors + errors);
        }
    }

    public IDisposable SubscribeProjectMetrics(Action<string> onFlush)
    {
        ArgumentNullException.ThrowIfNull(onFlush);
        lock (_listenerLock) { _listeners = [.. _listeners, onFlush]; }
        return new ListenerSubscription(this, onFlush);
    }

    public void NoteRemoteRollups(IEnumerable<string> projectIds)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        foreach (var projectId in projectIds) { _remoteRollups.TryAdd(projectId, 0); }
    }

    public IReadOnlyCollection<string> TakeRemoteRollups()
    {
        var taken = new List<string>();
        foreach (var (projectId, _) in _remoteRollups)
        {
            if (_remoteRollups.TryRemove(projectId, out _)) { taken.Add(projectId); }
        }

        return taken;
    }

    public void NotifyFlushed(IEnumerable<string> projectIds)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        var listeners = Volatile.Read(ref _listeners);
        if (listeners.Length == 0) { return; }
        foreach (var projectId in projectIds)
        {
            for (var i = 0; i < listeners.Length; i++) { listeners[i](projectId); }
        }
    }

    private Bucket? Resolve(MetricBucketKey key)
    {
        if (_buckets.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (Interlocked.Increment(ref _bucketCount) > config.MaxInflightBuckets)
        {
            Interlocked.Decrement(ref _bucketCount);
            return _buckets.TryGetValue(key, out var late) ? late : null;
        }

        var created = new Bucket(key, BillingFor(key));
        if (_buckets.TryAdd(key, created))
        {
            return created;
        }

        Interlocked.Decrement(ref _bucketCount);
        return _buckets.TryGetValue(key, out var raced) ? raced : null;
    }

    private void Unsubscribe(Action<string> listener)
    {
        lock (_listenerLock)
        {
            var index = Array.IndexOf(_listeners, listener);
            if (index >= 0)
            {
                _listeners = [.. _listeners[..index], .. _listeners[(index + 1)..]];
            }
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct PaddedCounter
    {
        [FieldOffset(0)] public long Value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct BucketShard
    {
        [FieldOffset(0)] public long Requests;
        [FieldOffset(8)] public long Status2xx;
        [FieldOffset(16)] public long Status4xx;
        [FieldOffset(24)] public long Status5xx;
        [FieldOffset(32)] public long BytesIn;
        [FieldOffset(40)] public long BytesOut;
        [FieldOffset(48)] public long LatencySumUs;
        [FieldOffset(56)] public long MaxLatencyUs;
        [FieldOffset(64)] public int InFlight;
        [FieldOffset(72)] public long ClientClosed;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct BillableShard
    {
        [FieldOffset(0)] public long Requests;
        [FieldOffset(8)] public long RowsRead;
        [FieldOffset(16)] public long RowsWritten;
        [FieldOffset(24)] public long Frames;
        [FieldOffset(32)] public long BytesIn;
        [FieldOffset(40)] public long BytesOut;
    }

    private sealed record BillingMonth(long From, long To, string Period);

    private sealed class Bucket(MetricBucketKey key, BillableCounter? billing)
    {
        public readonly MetricBucketKey Key = key;
        public readonly BillableCounter? Billing = billing;
        public readonly BucketShard[] Shards = new BucketShard[ShardCount];
        public readonly long[] Histogram = new long[ShardCount * MetricTotals.HistogramBuckets];
        public int Queued;
        public int Retired;

        public bool HasInFlight()
        {
            for (var i = 0; i < Shards.Length; i++)
            {
                if (Volatile.Read(ref Shards[i].InFlight) != 0) { return true; }
            }

            return false;
        }

        public bool IsEmpty()
        {
            for (var i = 0; i < Shards.Length; i++)
            {
                ref var shard = ref Shards[i];
                if (Volatile.Read(ref shard.Requests) != 0
                    || Volatile.Read(ref shard.BytesIn) != 0
                    || Volatile.Read(ref shard.BytesOut) != 0
                    || Volatile.Read(ref shard.LatencySumUs) != 0)
                {
                    return false;
                }
            }

            for (var i = 0; i < Histogram.Length; i++)
            {
                if (Volatile.Read(ref Histogram[i]) != 0) { return false; }
            }

            return true;
        }

        public MetricTotals? DrainTotals() => CollectTotals(drain: true);

        public MetricTotals? SnapshotTotals() => CollectTotals(drain: false);

        public (long Requests, long Errors) SnapshotTraffic()
        {
            long requests = 0, errors = 0;
            for (var i = 0; i < Shards.Length; i++)
            {
                ref var shard = ref Shards[i];
                requests += Volatile.Read(ref shard.Requests);
                errors += Volatile.Read(ref shard.Status4xx) + Volatile.Read(ref shard.Status5xx);
            }

            return (requests, errors);
        }

        private MetricTotals? CollectTotals(bool drain)
        {
            long req = 0, s2 = 0, s4 = 0, s5 = 0, closed = 0, bin = 0, bout = 0, lat = 0, max = 0;
            var hasHist = false;
            Span<long> hist = stackalloc long[MetricTotals.HistogramBuckets];
            for (var s = 0; s < Shards.Length; s++)
            {
                ref var shard = ref Shards[s];
                req += drain ? Interlocked.Exchange(ref shard.Requests, 0) : Volatile.Read(ref shard.Requests);
                s2 += drain ? Interlocked.Exchange(ref shard.Status2xx, 0) : Volatile.Read(ref shard.Status2xx);
                s4 += drain ? Interlocked.Exchange(ref shard.Status4xx, 0) : Volatile.Read(ref shard.Status4xx);
                s5 += drain ? Interlocked.Exchange(ref shard.Status5xx, 0) : Volatile.Read(ref shard.Status5xx);
                closed += drain ? Interlocked.Exchange(ref shard.ClientClosed, 0) : Volatile.Read(ref shard.ClientClosed);
                bin += drain ? Interlocked.Exchange(ref shard.BytesIn, 0) : Volatile.Read(ref shard.BytesIn);
                bout += drain ? Interlocked.Exchange(ref shard.BytesOut, 0) : Volatile.Read(ref shard.BytesOut);
                lat += drain ? Interlocked.Exchange(ref shard.LatencySumUs, 0) : Volatile.Read(ref shard.LatencySumUs);
                var shardMax = drain ? Interlocked.Exchange(ref shard.MaxLatencyUs, 0) : Volatile.Read(ref shard.MaxLatencyUs);
                if (shardMax > max) { max = shardMax; }
                var offset = s * MetricTotals.HistogramBuckets;
                for (var i = 0; i < hist.Length; i++)
                {
                    var v = drain ? Interlocked.Exchange(ref Histogram[offset + i], 0) : Volatile.Read(ref Histogram[offset + i]);
                    if (v != 0)
                    {
                        hist[i] += v;
                        hasHist = true;
                    }
                }
            }

            if (req == 0 && bin == 0 && bout == 0 && lat == 0 && !hasHist) { return null; }
            var totals = new MetricTotals
            {
                Requests = req,
                Status2xx = s2,
                Status4xx = s4,
                Status5xx = s5,
                ClientClosed = closed,
                BytesIn = bin,
                BytesOut = bout,
                LatencySumUs = lat,
                MaxLatencyUs = max,
            };
            hist.CopyTo(totals.Histogram);
            return totals;
        }
    }

    private sealed class BillableCounter(BillableKey key)
    {
        public readonly BillableKey Key = key;
        private readonly BillableShard[] _shards = new BillableShard[ShardCount];
        public volatile string? OwnerId;
        public int Queued;

        public void Add(OriginUsage usage, int shardIndex)
        {
            if (usage.OwnerId is { } owner) { OwnerId = owner; }
            ref var shard = ref _shards[shardIndex];
            if (usage.Requests != 0) { Interlocked.Add(ref shard.Requests, usage.Requests); }
            if (usage.RowsRead != 0) { Interlocked.Add(ref shard.RowsRead, usage.RowsRead); }
            if (usage.RowsWritten != 0) { Interlocked.Add(ref shard.RowsWritten, usage.RowsWritten); }
            if (usage.Frames != 0) { Interlocked.Add(ref shard.Frames, usage.Frames); }
            if (usage.BytesIn != 0) { Interlocked.Add(ref shard.BytesIn, usage.BytesIn); }
            if (usage.BytesOut != 0) { Interlocked.Add(ref shard.BytesOut, usage.BytesOut); }
        }

        public OriginUsage Drain()
        {
            long req = 0, rowsRead = 0, rowsWritten = 0, frames = 0, bytesIn = 0, bytesOut = 0;
            for (var i = 0; i < _shards.Length; i++)
            {
                ref var shard = ref _shards[i];
                req += Interlocked.Exchange(ref shard.Requests, 0);
                rowsRead += Interlocked.Exchange(ref shard.RowsRead, 0);
                rowsWritten += Interlocked.Exchange(ref shard.RowsWritten, 0);
                frames += Interlocked.Exchange(ref shard.Frames, 0);
                bytesIn += Interlocked.Exchange(ref shard.BytesIn, 0);
                bytesOut += Interlocked.Exchange(ref shard.BytesOut, 0);
            }

            return new OriginUsage(req, rowsRead, rowsWritten, frames, bytesIn, bytesOut);
        }
    }

    private sealed class ListenerSubscription(MetricsAggregator owner, Action<string> listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unsubscribe(listener);
            }
        }
    }
}

public readonly record struct BillableKey(string ProjectId, string Period);

public readonly record struct BillableDelta(string ProjectId, string Period, OriginUsage Usage)
{
    public long Requests => Usage.Requests;
}
