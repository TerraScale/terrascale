using System.Collections.Concurrent;

namespace TerraScale.Server.Features.Analytics;

public sealed class MetricsAggregator(AnalyticsConfig config, TimeProvider timeProvider)
{
    private const long StaleAfterSeconds = 120;

    private readonly ConcurrentDictionary<MetricBucketKey, MetricAccumulator> _buckets = new();
    private readonly Lock _listenerLock = new();
    private Action<string>[] _listeners = [];
    private long _bucketCount;
    private long _droppedRecords;
    private long _recordedRequests;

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
        if (Resolve(key) is not { } accumulator)
        {
            Interlocked.Increment(ref _droppedRecords);
            return;
        }

        var timed = !string.Equals(endpointGroup, EndpointGroups.Realtime, StringComparison.Ordinal);
        accumulator.Add(statusCode, Math.Max(0, latencyUs), Math.Max(0, bytesIn), Math.Max(0, bytesOut), timed);
        Interlocked.Increment(ref _recordedRequests);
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

public sealed class MetricAccumulator
{
    private readonly long[] _histogram = new long[MetricTotals.HistogramBuckets];
    private long _requests;
    private long _status2xx;
    private long _status4xx;
    private long _status5xx;
    private long _bytesIn;
    private long _bytesOut;
    private long _latencySumUs;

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
            Interlocked.Add(ref _latencySumUs, latencyUs);
            Interlocked.Increment(ref _histogram[LatencyHistogram.IndexFor(latencyUs)]);
        }
    }

    public void Merge(MetricTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        Interlocked.Add(ref _requests, totals.Requests);
        Interlocked.Add(ref _status2xx, totals.Status2xx);
        Interlocked.Add(ref _status4xx, totals.Status4xx);
        Interlocked.Add(ref _status5xx, totals.Status5xx);
        Interlocked.Add(ref _bytesIn, totals.BytesIn);
        Interlocked.Add(ref _bytesOut, totals.BytesOut);
        Interlocked.Add(ref _latencySumUs, totals.LatencySumUs);
        for (var i = 0; i < _histogram.Length; i++)
        {
            Interlocked.Add(ref _histogram[i], totals.Histogram[i]);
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
        };
        for (var i = 0; i < _histogram.Length; i++)
        {
            totals.Histogram[i] = Interlocked.Exchange(ref _histogram[i], 0);
        }

        return totals;
    }

    public MetricTotals Peek()
    {
        var totals = new MetricTotals
        {
            Requests = Interlocked.Read(ref _requests),
            Status2xx = Interlocked.Read(ref _status2xx),
            Status4xx = Interlocked.Read(ref _status4xx),
            Status5xx = Interlocked.Read(ref _status5xx),
            BytesIn = Interlocked.Read(ref _bytesIn),
            BytesOut = Interlocked.Read(ref _bytesOut),
            LatencySumUs = Interlocked.Read(ref _latencySumUs),
        };
        for (var i = 0; i < _histogram.Length; i++)
        {
            totals.Histogram[i] = Interlocked.Read(ref _histogram[i]);
        }

        return totals;
    }
}
