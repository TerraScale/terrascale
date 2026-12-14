using System.Collections.Concurrent;

namespace TerraScale.Server.Features.Analytics;

public sealed class MetricsAggregator(AnalyticsConfig config, TimeProvider timeProvider)
{
    private const long StaleAfterSeconds = 120;

    private readonly ConcurrentDictionary<MetricBucketKey, Bucket> _buckets = new();
    private readonly Lock _pendingGate = new();
    private Dictionary<string, List<Bucket>> _pending = new(StringComparer.Ordinal);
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
    private BillingMonth? _period;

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
        var minute = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        var key = new MetricBucketKey(minute, projectId, database ?? string.Empty, endpointGroup, region);
        Record(key, 1, statusCode, latencyUs, bytesIn, bytesOut, new OriginUsage(operations, rowsRead, rowsWritten, 0, bytesIn, bytesOut));
    }

    internal void Record(in MetricBucketKey key, long requests, int statusCode, long latencyUs, long bytesIn, long bytesOut, OriginUsage usage)
    {
        if (usage.Requests > 0 && EndpointGroups.IsBillable(key.EndpointGroup)
            && QueueUsage?.Invoke(key.ProjectId, PeriodOf(key.MinuteEpoch), usage) == true)
        {
            usage = default;
        }

        var timed = key.EndpointGroup != EndpointGroups.Realtime;
        var elapsed = Math.Max(0, latencyUs);
        while (Resolve(key) is { } bucket)
        {
            lock (bucket.Gate)
            {
                if (bucket.Retired) { continue; }
                CountBillable(bucket.Billing, usage);
                var totals = Pending(bucket);
                totals.Requests += requests;
                if (statusCode is >= 200 and < 300) { totals.Status2xx += requests; }
                else if (statusCode is >= 400 and < 500) { totals.Status4xx += requests; }
                else if (statusCode >= 500) { totals.Status5xx += requests; }
                totals.BytesIn += Math.Max(0, bytesIn);
                totals.BytesOut += Math.Max(0, bytesOut);
                if (timed)
                {
                    totals.LatencySumUs += elapsed;
                    totals.MaxLatencyUs = Math.Max(totals.MaxLatencyUs, elapsed);
                    totals.Histogram[LatencyHistogram.IndexFor(elapsed)]++;
                }
            }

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
            lock (bucket.Gate)
            {
                if (bucket.Retired) { continue; }
                if (!restoring)
                {
                    CountBillable(bucket.Billing, UsageOf(delta));
                    Interlocked.Add(ref _recordedRequests, delta.Totals.Requests);
                }

                Pending(bucket).Add(delta.Totals);
                return;
            }
        }

        if (!restoring) { CountBillable(BillingFor(delta.Key), UsageOf(delta)); }
        Interlocked.Add(ref _droppedRecords, delta.Totals.Requests);
    }

    private static OriginUsage UsageOf(MetricDelta delta) =>
        new(delta.Totals.Requests, 0, 0, 0, delta.Totals.BytesIn, delta.Totals.BytesOut);

    private MetricTotals Pending(Bucket bucket)
    {
        if (bucket.Totals is { } totals) { return totals; }
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(bucket.Key.ProjectId, out var list))
            {
                _pending[bucket.Key.ProjectId] = list = [];
            }

            list.Add(bucket);
        }

        return bucket.Totals = new MetricTotals();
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
            lock (counter.Gate)
            {
                drained.Add(new BillableDelta(counter.Key.ProjectId, counter.Key.Period, counter.Value));
                counter.Value = default;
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
        lock (counter.Gate)
        {
            if (counter.Value == default)
            {
                lock (_pendingGate) { _pendingBilling.Add(counter); }
            }

            counter.Value = counter.Value.Add(usage);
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
        Dictionary<string, List<Bucket>> pending;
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
        var stale = false;
        var drained = new List<MetricDelta>(pending.Values.Sum(static list => list.Count));
        foreach (var buckets in pending.Values)
        {
            foreach (var bucket in buckets)
            {
                lock (bucket.Gate)
                {
                    if (bucket.Totals is { IsEmpty: false } totals)
                    {
                        drained.Add(new MetricDelta(bucket.Key, totals));
                    }

                    bucket.Totals = null;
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
            if (key.MinuteEpoch >= cutoff) { continue; }
            lock (bucket.Gate)
            {
                if (bucket.Totals is null && _buckets.TryRemove(new KeyValuePair<MetricBucketKey, Bucket>(key, bucket)))
                {
                    bucket.Retired = true;
                    Interlocked.Decrement(ref _bucketCount);
                }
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
            if (!_pending.TryGetValue(projectId, out var list)) { return []; }
            buckets = [.. list];
        }

        var snapshot = new List<MetricDelta>(buckets.Length);
        foreach (var bucket in buckets)
        {
            var key = bucket.Key;
            if (key.MinuteEpoch < fromEpoch || key.MinuteEpoch >= toEpoch || (database is not null && key.Database != database))
            {
                continue;
            }

            lock (bucket.Gate)
            {
                if (bucket.Totals is { IsEmpty: false } totals)
                {
                    var copy = new MetricTotals();
                    copy.Add(totals);
                    snapshot.Add(new MetricDelta(key, copy));
                }
            }
        }

        return snapshot;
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
        public readonly Lock Gate = new();
        public readonly MetricBucketKey Key = key;
        public readonly BillableCounter? Billing = billing;
        public MetricTotals? Totals;
        public bool Retired;
    }

    private sealed class BillableCounter(BillableKey key)
    {
        public readonly BillableKey Key = key;
        public readonly Lock Gate = new();
        public OriginUsage Value;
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
