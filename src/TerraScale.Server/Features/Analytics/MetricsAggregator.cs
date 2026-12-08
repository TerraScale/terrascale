using System.Collections.Concurrent;

namespace TerraScale.Server.Features.Analytics;

public sealed class MetricsAggregator(AnalyticsConfig config, TimeProvider timeProvider)
{
    private const long StaleAfterSeconds = 120;

    private readonly ConcurrentDictionary<MetricBucketKey, MetricAccumulator> _buckets = new();
    private readonly ConcurrentDictionary<BillableKey, BillableCounter> _billable = new();
    private readonly ConcurrentDictionary<string, byte> _remoteRollups = new(StringComparer.Ordinal);
    private readonly Lock _listenerLock = new();
    private Action<string>[] _listeners = [];
    private long _bucketCount;
    private long _droppedRecords;
    private long _recordedRequests;
    private BillingMonth? _period;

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
        long bytesOut)
    {
        var minute = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        var key = new MetricBucketKey(minute, projectId, database ?? string.Empty, endpointGroup, region);
        CountBillable(key, 1);
        if (Resolve(key) is not { } accumulator)
        {
            Interlocked.Increment(ref _droppedRecords);
            return;
        }

        var timed = !string.Equals(endpointGroup, EndpointGroups.Realtime, StringComparison.Ordinal);
        accumulator.Add(statusCode, Math.Max(0, latencyUs), Math.Max(0, bytesIn), Math.Max(0, bytesOut), timed);
        Interlocked.Increment(ref _recordedRequests);
    }

    public void Record(MetricDelta delta)
    {
        ArgumentNullException.ThrowIfNull(delta.Totals);
        CountBillable(delta.Key, delta.Totals.Requests);
        if (Resolve(delta.Key) is { } accumulator)
        {
            accumulator.Merge(delta.Totals);
            Interlocked.Add(ref _recordedRequests, delta.Totals.Requests);
        }
        else
        {
            Interlocked.Add(ref _droppedRecords, delta.Totals.Requests);
        }
    }

    public IReadOnlyList<BillableDelta> DrainBillable()
    {
        var now = timeProvider.GetUtcNow();
        var expired = AnalyticsStore.BillingPeriod(now.AddMonths(-1).ToUnixTimeSeconds());
        var drained = new List<BillableDelta>();
        foreach (var (key, counter) in _billable)
        {
            var count = Interlocked.Exchange(ref counter.Value, 0);
            if (count > 0)
            {
                drained.Add(new BillableDelta(key.ProjectId, key.Period, count));
            }
            else if (string.CompareOrdinal(key.Period, expired) < 0)
            {
                _billable.TryRemove(new KeyValuePair<BillableKey, BillableCounter>(key, counter));
            }
        }

        return drained;
    }

    public void RestoreBillable(IReadOnlyList<BillableDelta> deltas)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        for (var i = 0; i < deltas.Count; i++)
        {
            var counter = _billable.GetOrAdd(new BillableKey(deltas[i].ProjectId, deltas[i].Period), static _ => new BillableCounter());
            Interlocked.Add(ref counter.Value, deltas[i].Requests);
        }
    }

    private void CountBillable(MetricBucketKey key, long requests)
    {
        if (requests <= 0 || !EndpointGroups.IsBillable(key.EndpointGroup))
        {
            return;
        }

        var counter = _billable.GetOrAdd(new BillableKey(key.ProjectId, PeriodOf(key.MinuteEpoch)), static _ => new BillableCounter());
        Interlocked.Add(ref counter.Value, requests);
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
        var cutoff = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60) - StaleAfterSeconds;
        var drained = new List<MetricDelta>();
        foreach (var (key, accumulator) in _buckets)
        {
            var totals = accumulator.Drain();
            if (totals.IsEmpty && key.MinuteEpoch < cutoff && _buckets.TryRemove(new KeyValuePair<MetricBucketKey, MetricAccumulator>(key, accumulator)))
            {
                Interlocked.Decrement(ref _bucketCount);
                totals = accumulator.Drain();
            }

            if (!totals.IsEmpty)
            {
                drained.Add(new MetricDelta(key, totals));
            }
        }

        return drained;
    }

    public void Restore(IReadOnlyList<MetricDelta> deltas)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        for (var i = 0; i < deltas.Count; i++)
        {
            if (Resolve(deltas[i].Key) is { } accumulator)
            {
                accumulator.Merge(deltas[i].Totals);
            }
            else
            {
                Interlocked.Add(ref _droppedRecords, deltas[i].Totals.Requests);
            }
        }
    }

    public IReadOnlyList<MetricDelta> SnapshotLiveDeltas(string projectId, string? database, long fromEpoch, long toEpoch)
    {
        var snapshot = new List<MetricDelta>();
        foreach (var (key, accumulator) in _buckets)
        {
            if (!string.Equals(key.ProjectId, projectId, StringComparison.Ordinal)
                || key.MinuteEpoch < fromEpoch
                || key.MinuteEpoch >= toEpoch
                || (database is not null && !string.Equals(key.Database, database, StringComparison.Ordinal)))
            {
                continue;
            }

            var totals = accumulator.Peek();
            if (!totals.IsEmpty)
            {
                snapshot.Add(new MetricDelta(key, totals));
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
        foreach (var projectId in _remoteRollups.Keys)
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

    private MetricAccumulator? Resolve(MetricBucketKey key)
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

        var created = new MetricAccumulator();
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

    private sealed class BillableCounter
    {
        public long Value;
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

public readonly record struct BillableDelta(string ProjectId, string Period, long Requests);

public sealed class MetricAccumulator
{
    private readonly Lock _gate = new();
    private MetricTotals _totals = new();

    public void Add(int statusCode, long latencyUs, long bytesIn, long bytesOut, bool timed = true)
    {
        lock (_gate)
        {
            var totals = _totals;
            totals.Requests++;
            if (statusCode is >= 200 and < 300)
            {
                totals.Status2xx++;
            }
            else if (statusCode is >= 400 and < 500)
            {
                totals.Status4xx++;
            }
            else if (statusCode >= 500)
            {
                totals.Status5xx++;
            }

            totals.BytesIn += Math.Max(0, bytesIn);
            totals.BytesOut += Math.Max(0, bytesOut);
            if (timed)
            {
                totals.LatencySumUs += latencyUs;
                totals.MaxLatencyUs = Math.Max(totals.MaxLatencyUs, latencyUs);
                totals.Histogram[LatencyHistogram.IndexFor(latencyUs)]++;
            }
        }
    }

    public void Merge(MetricTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        lock (_gate)
        {
            _totals.Add(totals);
        }
    }

    public MetricTotals Drain()
    {
        lock (_gate)
        {
            var drained = _totals;
            _totals = new MetricTotals();
            return drained;
        }
    }

    public MetricTotals Peek()
    {
        var copy = new MetricTotals();
        lock (_gate)
        {
            copy.Add(_totals);
        }

        return copy;
    }
}
