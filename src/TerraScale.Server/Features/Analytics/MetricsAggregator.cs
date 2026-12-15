using System.Collections.Concurrent;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class MetricsAggregator(AnalyticsConfig config, TimeProvider timeProvider)
{
    private const long StaleAfterSeconds = 120;
    private const long MinuteCacheWindowMs = 250;

    private readonly bool _isSystemTime = ReferenceEquals(timeProvider, TimeProvider.System);
    private readonly ConcurrentDictionary<MetricBucketKey, Bucket> _buckets = new();
    private readonly Lock _pendingGate = new();
    private Dictionary<string, Dictionary<string, List<Bucket>>> _pending = new(StringComparer.Ordinal);
    private long _lastSweep;
    private bool _drainedStale;
    private readonly ConcurrentDictionary<BillableKey, BillableCounter> _billable = new();
    private List<BillableCounter> _pendingBilling = [];
    private int _billingSweepMonth;
    private readonly ConcurrentDictionary<string, byte> _remoteRollups = new(StringComparer.Ordinal);
    private readonly Lock _listenerLock = new();
    private Action<string>[] _listeners = [];
    private long _bucketCount;
    private long _droppedRecords;
    private long _recordedRequests;
    private long _cachedMinuteTick = long.MinValue;
    private long _cachedMinuteEpoch;
    private BillingMonth? _period;

    internal Func<string, string, OriginUsage, ValueTask<bool>>? QueueUsageAsync { get; set; }
    internal Func<string, string, OriginUsage, bool>? QueueUsage { get; set; }

    public int MaxInflightBuckets => config.MaxInflightBuckets;

    public string Region => config.Region;

    public long ActiveBuckets => Interlocked.Read(ref _bucketCount);

    public long DroppedRecords => Interlocked.Read(ref _droppedRecords);

    public long RecordedRequests => Interlocked.Read(ref _recordedRequests);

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
        long operations = 1)
    {
        var minute = CurrentMinuteEpoch();
        var key = new MetricBucketKey(minute, projectId, database ?? string.Empty, endpointGroup, region);
        Record(key, 1, statusCode, latencyUs, bytesIn, bytesOut, new OriginUsage(operations, rowsRead, rowsWritten, 0, bytesIn, bytesOut));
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
        if (usage.Requests > 0 && EndpointGroups.IsBillable(key.EndpointGroup)
            && QueueUsage?.Invoke(key.ProjectId, PeriodOf(key.MinuteEpoch), usage) == true)
        {
            usage = default;
        }

        RecordCore(key, requests, statusCode, latencyUs, bytesIn, bytesOut, usage);
    }

    private void RecordCore(in MetricBucketKey key, long requests, int statusCode, long latencyUs, long bytesIn, long bytesOut, OriginUsage usage)
    {
        var timed = key.EndpointGroup != EndpointGroups.Realtime;
        var elapsed = Math.Max(0, latencyUs);
        while (Resolve(key) is { } bucket)
        {
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                continue;
            }

            Interlocked.Increment(ref bucket.InFlight);
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                Interlocked.Decrement(ref bucket.InFlight);
                continue;
            }

            try
            {
                Interlocked.Add(ref bucket.Requests, requests);
                if (statusCode is >= 200 and < 300) { Interlocked.Add(ref bucket.Status2xx, requests); }
                else if (statusCode is >= 400 and < 500) { Interlocked.Add(ref bucket.Status4xx, requests); }
                else if (statusCode >= 500) { Interlocked.Add(ref bucket.Status5xx, requests); }
                if (bytesIn > 0) { Interlocked.Add(ref bucket.BytesIn, bytesIn); }
                if (bytesOut > 0) { Interlocked.Add(ref bucket.BytesOut, bytesOut); }
                if (timed)
                {
                    if (elapsed > 0)
                    {
                        Interlocked.Add(ref bucket.LatencySumUs, elapsed);
                        UpdateMax(ref bucket.MaxLatencyUs, elapsed);
                    }

                    Interlocked.Increment(ref bucket.Histogram[LatencyHistogram.IndexFor(elapsed)]);
                }

                EnqueuePendingBucket(bucket);
            }
            finally
            {
                Interlocked.Decrement(ref bucket.InFlight);
            }

            CountBillable(bucket.Billing, usage);
            Interlocked.Add(ref _recordedRequests, requests);
            return;
        }

        CountBillable(BillingFor(key), usage);
        Interlocked.Add(ref _droppedRecords, requests);
    }

    public void Record(MetricDelta delta)
    {
        ArgumentNullException.ThrowIfNull(delta.Totals);
        Merge(delta, restoring: false);
    }

    private void Merge(MetricDelta delta, bool restoring)
    {
        while (Resolve(delta.Key) is { } bucket)
        {
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                continue;
            }

            Interlocked.Increment(ref bucket.InFlight);
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                Interlocked.Decrement(ref bucket.InFlight);
                continue;
            }

            try
            {
                var totals = delta.Totals;
                if (totals.Requests != 0) { Interlocked.Add(ref bucket.Requests, totals.Requests); }
                if (totals.Status2xx != 0) { Interlocked.Add(ref bucket.Status2xx, totals.Status2xx); }
                if (totals.Status4xx != 0) { Interlocked.Add(ref bucket.Status4xx, totals.Status4xx); }
                if (totals.Status5xx != 0) { Interlocked.Add(ref bucket.Status5xx, totals.Status5xx); }
                if (totals.BytesIn != 0) { Interlocked.Add(ref bucket.BytesIn, totals.BytesIn); }
                if (totals.BytesOut != 0) { Interlocked.Add(ref bucket.BytesOut, totals.BytesOut); }
                if (totals.LatencySumUs != 0) { Interlocked.Add(ref bucket.LatencySumUs, totals.LatencySumUs); }
                if (totals.MaxLatencyUs > 0) { UpdateMax(ref bucket.MaxLatencyUs, totals.MaxLatencyUs); }
                for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
                {
                    var count = totals.Histogram[i];
                    if (count != 0) { Interlocked.Add(ref bucket.Histogram[i], count); }
                }

                EnqueuePendingBucket(bucket);
            }
            finally
            {
                Interlocked.Decrement(ref bucket.InFlight);
            }

            if (!restoring)
            {
                CountBillable(bucket.Billing, UsageOf(delta));
                Interlocked.Add(ref _recordedRequests, delta.Totals.Requests);
            }

            return;
        }

        if (!restoring) { CountBillable(BillingFor(delta.Key), UsageOf(delta)); }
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
                drained.Add(new BillableDelta(counter.Key.ProjectId, counter.Key.Period, usage));
            }
        }

        return drained;
    }

    public void RestoreBillable(IReadOnlyList<BillableDelta> deltas)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        for (var i = 0; i < deltas.Count; i++)
        {
            var key = new BillableKey(deltas[i].ProjectId, deltas[i].Period);
            CountBillable(_billable.GetOrAdd(key, static k => new BillableCounter(k)), deltas[i].Usage);
        }
    }

    private BillableCounter? BillingFor(MetricBucketKey key) => EndpointGroups.IsBillable(key.EndpointGroup)
        ? _billable.GetOrAdd(new BillableKey(key.ProjectId, PeriodOf(key.MinuteEpoch)), static k => new BillableCounter(k))
        : null;

    private void CountBillable(BillableCounter? counter, OriginUsage usage)
    {
        if (counter is null || usage == default) { return; }
        counter.Add(usage);
        if (Volatile.Read(ref counter.Queued) == 0 && Interlocked.Exchange(ref counter.Queued, 1) == 0)
        {
            lock (_pendingGate) { _pendingBilling.Add(counter); }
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
                || Volatile.Read(ref bucket.InFlight) != 0
                || !bucket.IsEmpty())
            {
                continue;
            }

            if (Interlocked.CompareExchange(ref bucket.Retired, 1, 0) != 0)
            {
                continue;
            }

            if (Volatile.Read(ref bucket.InFlight) == 0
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

        if (selected is null)
        {
            return;
        }

        for (var i = 0; i < selected.Count; i++)
        {
            var bucket = selected[i];
            var key = bucket.Key;
            if (key.MinuteEpoch < fromEpoch || key.MinuteEpoch >= toEpoch)
            {
                continue;
            }

            var (requests, errors) = bucket.SnapshotTraffic();
            if (requests == 0 && errors == 0)
            {
                continue;
            }

            var existing = totals.GetValueOrDefault(key.Database);
            totals[key.Database] = new DatabaseTrafficSummary(
                existing.Requests + requests,
                existing.Errors + errors);
        }
    }

    public IDisposable SubscribeProjectMetrics(Action<string> onFlush)
    {
        ArgumentNullException.ThrowIfNull(onFlush);
        lock (_listenerLock)
        {
            _listeners = [.. _listeners, onFlush];
        }

        return new ListenerSubscription(this, onFlush);
    }

    public void NoteRemoteRollups(IEnumerable<string> projectIds)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        foreach (var projectId in projectIds)
        {
            _remoteRollups.TryAdd(projectId, 0);
        }
    }

    public IReadOnlyCollection<string> TakeRemoteRollups()
    {
        var taken = new List<string>();
        foreach (var (projectId, _) in _remoteRollups)
        {
            if (_remoteRollups.TryRemove(projectId, out _))
            {
                taken.Add(projectId);
            }
        }

        return taken;
    }

    public void NotifyFlushed(IEnumerable<string> projectIds)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        var listeners = Volatile.Read(ref _listeners);
        if (listeners.Length == 0)
        {
            return;
        }

        foreach (var projectId in projectIds)
        {
            for (var i = 0; i < listeners.Length; i++)
            {
                listeners[i](projectId);
            }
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

    private sealed record BillingMonth(long From, long To, string Period);

    private sealed class Bucket(MetricBucketKey key, BillableCounter? billing)
    {
        public readonly MetricBucketKey Key = key;
        public readonly BillableCounter? Billing = billing;
        public readonly long[] Histogram = new long[MetricTotals.HistogramBuckets];
        public long Requests;
        public long Status2xx;
        public long Status4xx;
        public long Status5xx;
        public long BytesIn;
        public long BytesOut;
        public long LatencySumUs;
        public long MaxLatencyUs;
        public int InFlight;
        public int Queued;
        public int Retired;

        public bool IsEmpty()
        {
            if (Volatile.Read(ref Requests) != 0
                || Volatile.Read(ref BytesIn) != 0
                || Volatile.Read(ref BytesOut) != 0
                || Volatile.Read(ref LatencySumUs) != 0)
            {
                return false;
            }

            for (var i = 0; i < Histogram.Length; i++)
            {
                if (Volatile.Read(ref Histogram[i]) != 0)
                {
                    return false;
                }
            }

            return true;
        }

        public MetricTotals? DrainTotals()
        {
            var req = Interlocked.Exchange(ref Requests, 0);
            var s2 = Interlocked.Exchange(ref Status2xx, 0);
            var s4 = Interlocked.Exchange(ref Status4xx, 0);
            var s5 = Interlocked.Exchange(ref Status5xx, 0);
            var bin = Interlocked.Exchange(ref BytesIn, 0);
            var bout = Interlocked.Exchange(ref BytesOut, 0);
            var lat = Interlocked.Exchange(ref LatencySumUs, 0);
            var max = Interlocked.Exchange(ref MaxLatencyUs, 0);
            var hasHist = false;
            Span<long> hist = stackalloc long[MetricTotals.HistogramBuckets];
            for (var i = 0; i < hist.Length; i++)
            {
                var v = Interlocked.Exchange(ref Histogram[i], 0);
                hist[i] = v;
                hasHist |= v != 0;
            }

            if (req == 0 && bin == 0 && bout == 0 && lat == 0 && !hasHist)
            {
                return null;
            }

            var totals = new MetricTotals
            {
                Requests = req,
                Status2xx = s2,
                Status4xx = s4,
                Status5xx = s5,
                BytesIn = bin,
                BytesOut = bout,
                LatencySumUs = lat,
                MaxLatencyUs = max,
            };
            hist.CopyTo(totals.Histogram);
            return totals;
        }

        public (long Requests, long Errors) SnapshotTraffic()
        {
            var requests = Volatile.Read(ref Requests);
            var errors = Volatile.Read(ref Status4xx) + Volatile.Read(ref Status5xx);
            return (requests, errors);
        }

        public MetricTotals? SnapshotTotals()
        {
            var req = Volatile.Read(ref Requests);
            var s2 = Volatile.Read(ref Status2xx);
            var s4 = Volatile.Read(ref Status4xx);
            var s5 = Volatile.Read(ref Status5xx);
            var bin = Volatile.Read(ref BytesIn);
            var bout = Volatile.Read(ref BytesOut);
            var lat = Volatile.Read(ref LatencySumUs);
            var max = Volatile.Read(ref MaxLatencyUs);
            var hasHist = false;
            Span<long> hist = stackalloc long[MetricTotals.HistogramBuckets];
            for (var i = 0; i < hist.Length; i++)
            {
                var v = Volatile.Read(ref Histogram[i]);
                hist[i] = v;
                hasHist |= v != 0;
            }

            if (req == 0 && bin == 0 && bout == 0 && lat == 0 && !hasHist)
            {
                return null;
            }

            var totals = new MetricTotals
            {
                Requests = req,
                Status2xx = s2,
                Status4xx = s4,
                Status5xx = s5,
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
        public long Requests;
        public long RowsRead;
        public long RowsWritten;
        public long Frames;
        public long BytesIn;
        public long BytesOut;
        public int Queued;

        public void Add(OriginUsage usage)
        {
            if (usage.Requests != 0) { Interlocked.Add(ref Requests, usage.Requests); }
            if (usage.RowsRead != 0) { Interlocked.Add(ref RowsRead, usage.RowsRead); }
            if (usage.RowsWritten != 0) { Interlocked.Add(ref RowsWritten, usage.RowsWritten); }
            if (usage.Frames != 0) { Interlocked.Add(ref Frames, usage.Frames); }
            if (usage.BytesIn != 0) { Interlocked.Add(ref BytesIn, usage.BytesIn); }
            if (usage.BytesOut != 0) { Interlocked.Add(ref BytesOut, usage.BytesOut); }
        }

        public OriginUsage Drain() => new(
            Interlocked.Exchange(ref Requests, 0),
            Interlocked.Exchange(ref RowsRead, 0),
            Interlocked.Exchange(ref RowsWritten, 0),
            Interlocked.Exchange(ref Frames, 0),
            Interlocked.Exchange(ref BytesIn, 0),
            Interlocked.Exchange(ref BytesOut, 0));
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
