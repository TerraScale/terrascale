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

        var billableKey = new BillableKey(key.ProjectId, PeriodOf(key.MinuteEpoch));
        if (!_billable.TryGetValue(billableKey, out var counter))
        {
            counter = _billable.GetOrAdd(billableKey, static _ => new BillableCounter());
        }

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
    private long _requests;
    private long _status2xx;
    private long _status4xx;
    private long _status5xx;
    private long _bytesIn;
    private long _bytesOut;
    private long _latencySumUs;
    private long _maxLatencyUs;
    private readonly long[] _histogram = new long[MetricTotals.HistogramBuckets];

    public void Add(int statusCode, long latencyUs, long bytesIn, long bytesOut, bool timed = true)
    {
        Interlocked.Increment(ref _requests);
        if (statusCode is >= 200 and < 300)
        {
            Interlocked.Increment(ref _status2xx);
        }
        else if (statusCode is >= 400 and < 500)
        {
            Interlocked.Increment(ref _status4xx);
        }
        else if (statusCode >= 500)
        {
            Interlocked.Increment(ref _status5xx);
        }

        if (bytesIn > 0)
        {
            Interlocked.Add(ref _bytesIn, bytesIn);
        }

        if (bytesOut > 0)
        {
            Interlocked.Add(ref _bytesOut, bytesOut);
        }

        if (timed)
        {
            if (latencyUs > 0)
            {
                Interlocked.Add(ref _latencySumUs, latencyUs);
                UpdateMaxLatency(latencyUs);
            }

            Interlocked.Increment(ref _histogram[LatencyHistogram.IndexFor(latencyUs)]);
        }
    }

    public void Merge(MetricTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        if (totals.Requests != 0)
        {
            Interlocked.Add(ref _requests, totals.Requests);
        }

        if (totals.Status2xx != 0)
        {
            Interlocked.Add(ref _status2xx, totals.Status2xx);
        }

        if (totals.Status4xx != 0)
        {
            Interlocked.Add(ref _status4xx, totals.Status4xx);
        }

        if (totals.Status5xx != 0)
        {
            Interlocked.Add(ref _status5xx, totals.Status5xx);
        }

        if (totals.BytesIn != 0)
        {
            Interlocked.Add(ref _bytesIn, totals.BytesIn);
        }

        if (totals.BytesOut != 0)
        {
            Interlocked.Add(ref _bytesOut, totals.BytesOut);
        }

        if (totals.LatencySumUs != 0)
        {
            Interlocked.Add(ref _latencySumUs, totals.LatencySumUs);
        }

        if (totals.MaxLatencyUs > 0)
        {
            UpdateMaxLatency(totals.MaxLatencyUs);
        }

        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            var count = totals.Histogram[i];
            if (count != 0)
            {
                Interlocked.Add(ref _histogram[i], count);
            }
        }
    }

    public MetricTotals Drain()
    {
        var totals = new MetricTotals
        {
            Requests = Interlocked.Exchange(ref _requests, 0),
            Status2xx = Interlocked.Exchange(ref _status2xx, 0),
            Status4xx = Interlocked.Exchange(ref _status4xx, 0),
            Status5xx = Interlocked.Exchange(ref _status5xx, 0),
            BytesIn = Interlocked.Exchange(ref _bytesIn, 0),
            BytesOut = Interlocked.Exchange(ref _bytesOut, 0),
            LatencySumUs = Interlocked.Exchange(ref _latencySumUs, 0),
            MaxLatencyUs = Interlocked.Exchange(ref _maxLatencyUs, 0),
        };
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            totals.Histogram[i] = Interlocked.Exchange(ref _histogram[i], 0);
        }

        return totals;
    }

    public MetricTotals Peek()
    {
        var copy = new MetricTotals
        {
            Requests = Volatile.Read(ref _requests),
            Status2xx = Volatile.Read(ref _status2xx),
            Status4xx = Volatile.Read(ref _status4xx),
            Status5xx = Volatile.Read(ref _status5xx),
            BytesIn = Volatile.Read(ref _bytesIn),
            BytesOut = Volatile.Read(ref _bytesOut),
            LatencySumUs = Volatile.Read(ref _latencySumUs),
            MaxLatencyUs = Volatile.Read(ref _maxLatencyUs),
        };
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            copy.Histogram[i] = Volatile.Read(ref _histogram[i]);
        }

        return copy;
    }

    private void UpdateMaxLatency(long latencyUs)
    {
        var current = Volatile.Read(ref _maxLatencyUs);
        while (latencyUs > current)
        {
            var previous = Interlocked.CompareExchange(ref _maxLatencyUs, latencyUs, current);
            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }
}
