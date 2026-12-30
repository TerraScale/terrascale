using System.Collections.Concurrent;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal sealed class CustomMetricsAggregator
{
    private readonly CustomMetricsConfig _config;
    private readonly TimeProvider _time;
    private readonly AppLogStream? _logs;
    private readonly ConcurrentDictionary<string, AppCardinalityState> _cardinality = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<CustomMetricBucketKey, LiveBucket> _buckets = new();
    private readonly ConcurrentDictionary<string, byte> _removedProjects = new(StringComparer.Ordinal);
    private long _bucketCount;
    private long _recordedSamples;
    private long _cardinalityDropped;
    private long _capacityDropped;

    public CustomMetricsAggregator(CustomMetricsConfig config, TimeProvider time, AppLogStream? logs = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(time);
        _config = config;
        _time = time;
        _logs = logs;
    }

    public long RecordedSamples => Interlocked.Read(ref _recordedSamples);
    public long CardinalityDropped => Interlocked.Read(ref _cardinalityDropped);
    public long CapacityDropped => Interlocked.Read(ref _capacityDropped);
    public long ActiveBuckets => Interlocked.Read(ref _bucketCount);

    public bool Record(
        AppKey key,
        string normalizedName,
        CustomMetricKind kind,
        double value,
        IReadOnlyDictionary<string, string>? tags,
        string invocationId = "",
        string version = "")
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_removedProjects.ContainsKey(key.ProjectId) || !CustomMetricValidation.IsSafeSample(value))
        {
            return false;
        }

        if (kind == CustomMetricKind.Count && value < 0)
        {
            return false;
        }

        var tagsKey = CustomMetricValidation.CanonicalizeTags(tags, _config.MaxTagsPerMetric, out _);
        var seriesKey = new CustomMetricSeriesKey(normalizedName, kind, tagsKey);

        var appState = _cardinality.GetOrAdd(key.Id, static _ => new AppCardinalityState());
        if (!appState.TryAccept(seriesKey, _config.MaxNamesPerApp, _config.MaxSeriesPerMetric, _config.MaxSeriesPerApp, out var shouldWarn))
        {
            Interlocked.Increment(ref _cardinalityDropped);
            if (shouldWarn && _logs is not null)
            {
                _logs.RecordGuestLine(
                    key,
                    AppLogLevel.Warn,
                    $"Custom metrics cardinality limit reached (max {_config.MaxNamesPerApp} names, {_config.MaxSeriesPerMetric} tag combinations per metric, {_config.MaxSeriesPerApp} total); new combinations are dropped.",
                    null,
                    invocationId,
                    version);
            }

            return false;
        }

        var now = _time.GetUtcNow();
        var minuteEpoch = CustomMetricsWindow.Floor(now.ToUnixTimeSeconds(), CustomMetricsWindow.MinuteStep);
        var tsMs = now.ToUnixTimeMilliseconds();
        var bucketKey = new CustomMetricBucketKey(minuteEpoch, key.ProjectId, key.Name, normalizedName, kind, tagsKey);

        var bucket = GetOrCreateBucket(bucketKey);
        if (bucket is null)
        {
            Interlocked.Increment(ref _capacityDropped);
            return false;
        }

        if (_removedProjects.ContainsKey(key.ProjectId))
        {
            ClearProject(key.ProjectId);
            return false;
        }
        bucket.Record(kind, value, tsMs);
        Interlocked.Increment(ref _recordedSamples);
        return true;
    }

    public (int Names, int Series) GetCardinalityCounts(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _cardinality.TryGetValue(key.Id, out var state) ? state.SnapshotCounts() : (0, 0);
    }

    public List<CustomMetricDelta> DrainDeltas()
    {
        if (_buckets.IsEmpty)
        {
            return [];
        }

        var nowMinute = CustomMetricsWindow.Floor(_time.GetUtcNow().ToUnixTimeSeconds(), CustomMetricsWindow.MinuteStep);
        var result = new List<CustomMetricDelta>();
        foreach (var (key, bucket) in _buckets)
        {
            var drained = bucket.Drain();
            if (drained is not null && !drained.IsEmpty)
            {
                result.Add(new CustomMetricDelta(key, drained));
            }

            if (key.MinuteEpoch < nowMinute - CustomMetricsWindow.MinuteStep)
            {
                if (_buckets.TryRemove(new KeyValuePair<CustomMetricBucketKey, LiveBucket>(key, bucket)))
                {
                    Interlocked.Decrement(ref _bucketCount);
                    var tail = bucket.Drain();
                    if (tail is not null && !tail.IsEmpty)
                    {
                        result.Add(new CustomMetricDelta(key, tail));
                    }
                }
            }
        }

        return result;
    }

    public List<CustomMetricDelta> SnapshotLiveDeltas(
        AppKey key,
        long fromEpoch,
        long toEpoch,
        string? nameFilter = null)
    {
        var list = new List<CustomMetricDelta>();
        foreach (var (bucketKey, bucket) in _buckets)
        {
            if (!string.Equals(bucketKey.ProjectId, key.ProjectId, StringComparison.Ordinal)
                || !string.Equals(bucketKey.App, key.Name, StringComparison.Ordinal))
            {
                continue;
            }

            if (bucketKey.MinuteEpoch < fromEpoch || bucketKey.MinuteEpoch >= toEpoch)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(nameFilter)
                && !string.Equals(bucketKey.Name, nameFilter, StringComparison.Ordinal))
            {
                continue;
            }

            var snapshot = bucket.Snapshot();
            if (snapshot is not null && !snapshot.IsEmpty)
            {
                list.Add(new CustomMetricDelta(bucketKey, snapshot));
            }
        }

        return list;
    }

    public void Restore(IReadOnlyList<CustomMetricDelta> deltas)
    {
        for (var i = 0; i < deltas.Count; i++)
        {
            var delta = deltas[i];
            if (_removedProjects.ContainsKey(delta.Key.ProjectId)) { continue; }
            var bucket = GetOrCreateBucket(delta.Key);
            if (bucket is not null)
            {
                bucket.Merge(delta.Key.Kind, delta.Totals);
            }
        }
    }

    public void ClearApp(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _cardinality.TryRemove(key.Id, out _);
        foreach (var (bucketKey, bucket) in _buckets)
        {
            if (string.Equals(bucketKey.ProjectId, key.ProjectId, StringComparison.Ordinal)
                && string.Equals(bucketKey.App, key.Name, StringComparison.Ordinal))
            {
                if (_buckets.TryRemove(new KeyValuePair<CustomMetricBucketKey, LiveBucket>(bucketKey, bucket)))
                {
                    Interlocked.Decrement(ref _bucketCount);
                }
            }
        }
    }

    public void ClearProject(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        _removedProjects.TryAdd(projectId, 0);
        var prefix = projectId + "_";
        foreach (var id in _cardinality.Keys)
        {
            if (id.StartsWith(prefix, StringComparison.Ordinal))
            {
                _cardinality.TryRemove(id, out _);
            }
        }

        foreach (var (bucketKey, bucket) in _buckets)
        {
            if (string.Equals(bucketKey.ProjectId, projectId, StringComparison.Ordinal))
            {
                if (_buckets.TryRemove(new KeyValuePair<CustomMetricBucketKey, LiveBucket>(bucketKey, bucket)))
                {
                    Interlocked.Decrement(ref _bucketCount);
                }
            }
        }
    }

    private LiveBucket? GetOrCreateBucket(CustomMetricBucketKey key)
    {
        if (_buckets.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (Interlocked.Increment(ref _bucketCount) > _config.MaxInflightBuckets)
        {
            Interlocked.Decrement(ref _bucketCount);
            return _buckets.TryGetValue(key, out var concurrent) ? concurrent : null;
        }

        var created = new LiveBucket();
        if (_buckets.TryAdd(key, created))
        {
            return created;
        }

        Interlocked.Decrement(ref _bucketCount);
        return _buckets.TryGetValue(key, out var raced) ? raced : null;
    }

    private sealed class AppCardinalityState
    {
        private readonly Lock _gate = new();
        private readonly HashSet<CustomMetricSeriesKey> _knownSeries = [];
        private readonly Dictionary<string, int> _seriesByName = new(StringComparer.Ordinal);
        private bool _warned;

        public bool TryAccept(
            CustomMetricSeriesKey key,
            int maxNames,
            int maxSeriesPerMetric,
            int maxSeriesTotal,
            out bool shouldWarn)
        {
            shouldWarn = false;
            lock (_gate)
            {
                if (_knownSeries.Contains(key))
                {
                    return true;
                }

                if (_knownSeries.Count >= maxSeriesTotal)
                {
                    shouldWarn = MarkWarnedLocked();
                    return false;
                }

                if (_seriesByName.TryGetValue(key.Name, out var perMetric))
                {
                    if (perMetric >= maxSeriesPerMetric)
                    {
                        shouldWarn = MarkWarnedLocked();
                        return false;
                    }

                    _seriesByName[key.Name] = perMetric + 1;
                }
                else
                {
                    if (_seriesByName.Count >= maxNames)
                    {
                        shouldWarn = MarkWarnedLocked();
                        return false;
                    }

                    _seriesByName[key.Name] = 1;
                }

                _knownSeries.Add(key);
                return true;
            }
        }

        public (int Names, int Series) SnapshotCounts()
        {
            lock (_gate)
            {
                return (_seriesByName.Count, _knownSeries.Count);
            }
        }

        private bool MarkWarnedLocked()
        {
            if (_warned)
            {
                return false;
            }

            _warned = true;
            return true;
        }
    }

    private sealed class LiveBucket
    {
        private readonly Lock _gate = new();
        private CustomMetricTotals _totals = new();

        public void Record(CustomMetricKind kind, double value, long tsMs)
        {
            lock (_gate)
            {
                _totals.RecordSample(kind, value, tsMs);
            }
        }

        public void Merge(CustomMetricKind kind, CustomMetricTotals other)
        {
            lock (_gate)
            {
                _totals.MergeFrom(other, kind);
            }
        }

        public CustomMetricTotals? Drain()
        {
            lock (_gate)
            {
                if (_totals.IsEmpty)
                {
                    return null;
                }

                var drained = _totals;
                _totals = new CustomMetricTotals();
                return drained;
            }
        }

        public CustomMetricTotals? Snapshot()
        {
            lock (_gate)
            {
                if (_totals.IsEmpty)
                {
                    return null;
                }

                var copy = new CustomMetricTotals
                {
                    Samples = _totals.Samples,
                    Sum = _totals.Sum,
                    Min = _totals.Min,
                    Max = _totals.Max,
                    Last = _totals.Last,
                    LastTsMs = _totals.LastTsMs,
                };
                if (_totals.Histogram is { } hist)
                {
                    copy.Histogram = (long[])hist.Clone();
                }

                return copy;
            }
        }
    }
}
