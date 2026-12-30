using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed class AppMetricsObserver(AppMetricsAggregator aggregator) : IAppCallObserver
{
    public void Observe(AppCallMeasure measure)
    {
        try
        {
            aggregator.Record(measure);
        }
        catch
        {
        }
    }
}

internal sealed partial class AppMetricsAggregator(AppMetricsConfig config, TimeProvider timeProvider, AppInstanceManager? manager = null)
{
    public AppInstanceNodeMetrics? ReadInstances(AppKey key) =>
        manager is null ? null : MapInstances(manager.GetMetrics(key));

    public void AddFleetInstances(Fleet.FleetLocalMetricsSnapshot snapshot)
    {
        if (manager is null)
        {
            return;
        }

        foreach (var metrics in manager.GetAllMetrics())
        {
            snapshot.GetOrCreate(metrics.Key.Id).Instances = MapInstances(metrics);
        }
    }

    private AppInstanceNodeMetrics MapInstances(AppInstanceMetricsSnapshot value) => new(
        config.Node, value.InstancesNow, value.Calls, value.Starts, value.Hits, value.StartFailures,
        value.StartP50Micros, value.StartP95Micros, value.MemoryBytes, value.EvictionsIdle,
        value.EvictionsAge, value.EvictionsMemory, value.EvictionsDeploy, value.EvictionsShutdown,
        value.EvictionsEvicted, value.EvictionsFault, value.EvictionsMemoryLimit);

    private const long StaleAfterSeconds = 120;
    private const long MinuteCacheWindowMs = 250;
    private static readonly int ShardCount = Math.Min(16, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, Environment.ProcessorCount)));
    private static readonly int ShardMask = ShardCount - 1;

    private readonly bool _isSystemTime = ReferenceEquals(timeProvider, TimeProvider.System);
    private readonly ConcurrentDictionary<AppMetricKey, Bucket> _buckets = new();
    private readonly Bucket?[] _lastBuckets = new Bucket?[ShardCount];
    private readonly ConcurrentDictionary<AppReleaseKey, GaugeEntry> _gauges = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _appReleases = new(StringComparer.Ordinal);
    private readonly Lock _pendingGate = new();
    private Dictionary<string, Dictionary<string, List<Bucket>>> _pending = new(StringComparer.Ordinal);
    private long _lastSweep;
    private bool _drainedStale;
    private long _bucketCount;
    private long _droppedRecords;
    private long _cachedMinuteTick = long.MinValue;
    private long _cachedMinuteEpoch;

    public long ActiveBuckets => Interlocked.Read(ref _bucketCount);
    public long DroppedRecords => Interlocked.Read(ref _droppedRecords);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CurrentShard() => Thread.GetCurrentProcessorId() & ShardMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Record(AppCallMeasure measure)
    {
        var version = string.IsNullOrEmpty(measure.Version) ? "unknown" : measure.Version;
        var minute = CurrentMinuteEpoch();
        var shardIndex = CurrentShard();
        var bucket = ResolveFast(minute, measure.Key.ProjectId, measure.Key.Name, version, shardIndex);
        if (bucket is null)
        {
            Interlocked.Increment(ref _droppedRecords);
            return;
        }

        var durationUs = Math.Max(0, measure.Duration.Ticks / 10);
        var processorUs = Math.Max(0, measure.Processor.Ticks / 10);
        var bytesIn = Math.Max(0, measure.RequestBytes);
        var bytesOut = Math.Max(0, measure.ResponseBytes);
        var errorKind = AppErrorClassifier.Classify(measure.Status, measure.ErrorCode);
        var isBackground = measure.Trigger is AppTrigger.Cron or AppTrigger.Queue or AppTrigger.Job;
        var histIndex = AppDurationHistogram.IndexFor(durationUs);

        while (true)
        {
            ref var shard = ref bucket.Shards[shardIndex];
            Interlocked.Increment(ref shard.InFlight);
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                Interlocked.Decrement(ref shard.InFlight);
                bucket = ResolveSlow(new AppMetricKey(minute, measure.Key.ProjectId, measure.Key.Name, version), shardIndex);
                if (bucket is null)
                {
                    Interlocked.Increment(ref _droppedRecords);
                    return;
                }

                continue;
            }

            Interlocked.Increment(ref shard.Requests);
            switch (errorKind)
            {
                case AppErrorKind.None:
                    break;
                case AppErrorKind.Client:
                    Interlocked.Increment(ref shard.ErrorsClient);
                    break;
                case AppErrorKind.Server:
                    Interlocked.Increment(ref shard.ErrorsServer);
                    break;
                case AppErrorKind.Timeout:
                    Interlocked.Increment(ref shard.ErrorsTimeout);
                    break;
                case AppErrorKind.Limit:
                    Interlocked.Increment(ref shard.ErrorsLimit);
                    break;
                case AppErrorKind.Fault:
                    Interlocked.Increment(ref shard.ErrorsFault);
                    break;
                case AppErrorKind.Other:
                    Interlocked.Increment(ref shard.ErrorsOther);
                    break;
            }

            if (durationUs > 0)
            {
                Interlocked.Add(ref shard.DurationSumUs, durationUs);
                if (durationUs > Volatile.Read(ref shard.MaxDurationUs))
                {
                    UpdateMax(ref shard.MaxDurationUs, durationUs);
                }
            }

            if (processorUs > 0)
            {
                Interlocked.Add(ref shard.ProcessorUs, processorUs);
            }

            if (bytesIn > 0)
            {
                Interlocked.Add(ref shard.BytesIn, bytesIn);
            }

            if (bytesOut > 0)
            {
                Interlocked.Add(ref shard.BytesOut, bytesOut);
            }

            if (isBackground)
            {
                Interlocked.Increment(ref shard.BackgroundRuns);
                if (errorKind != AppErrorKind.None)
                {
                    Interlocked.Increment(ref shard.BackgroundFailures);
                }
            }

            Interlocked.Increment(ref bucket.Histogram[(shardIndex * AppDurationHistogram.BucketCount) + histIndex]);
            if (Volatile.Read(ref bucket.Queued) == 0)
            {
                EnqueuePending(bucket);
            }

            Interlocked.Decrement(ref shard.InFlight);
            return;
        }
    }

    public void RecordDeadLetter(AppKey key, string version)
    {
        ArgumentNullException.ThrowIfNull(key);
        var normalizedVersion = string.IsNullOrEmpty(version) ? "unknown" : version;
        var minute = CurrentMinuteEpoch();
        var shardIndex = CurrentShard();
        var bucket = ResolveSlow(new AppMetricKey(minute, key.ProjectId, key.Name, normalizedVersion), shardIndex);
        if (bucket is null)
        {
            Interlocked.Increment(ref _droppedRecords);
            return;
        }

        while (true)
        {
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                bucket = ResolveSlow(new AppMetricKey(minute, key.ProjectId, key.Name, normalizedVersion), shardIndex);
                if (bucket is null)
                {
                    Interlocked.Increment(ref _droppedRecords);
                    return;
                }

                continue;
            }

            ref var shard = ref bucket.Shards[shardIndex];
            Interlocked.Increment(ref shard.InFlight);
            if (Volatile.Read(ref bucket.Retired) != 0)
            {
                Interlocked.Decrement(ref shard.InFlight);
                continue;
            }

            try
            {
                Interlocked.Increment(ref shard.DeadLetters);
                if (Volatile.Read(ref bucket.Queued) == 0)
                {
                    EnqueuePending(bucket);
                }
            }
            finally
            {
                Interlocked.Decrement(ref shard.InFlight);
            }

            return;
        }
    }

    public IDisposable TrackStream(AppKey key, string version)
    {
        AddActiveStreams(key, version, 1);
        return new GaugeLease(this, key, version, isSocket: false);
    }

    public IDisposable TrackSocket(AppKey key, string version)
    {
        AddActiveSockets(key, version, 1);
        return new GaugeLease(this, key, version, isSocket: true);
    }

    public void AddActiveStreams(AppKey key, string version, long delta)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (delta == 0)
        {
            return;
        }

        var normalizedVersion = string.IsNullOrEmpty(version) ? "unknown" : version;
        var gauge = _gauges.GetOrAdd(new AppReleaseKey(key.ProjectId, key.Name, normalizedVersion), static _ => new GaugeEntry());
        var current = AddClamped(ref gauge.Streams, delta);
        if (delta > 0 && current > 0)
        {
            RecordPeak(key, normalizedVersion, current, isSocket: false);
        }
    }

    public void AddActiveSockets(AppKey key, string version, long delta)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (delta == 0)
        {
            return;
        }

        var normalizedVersion = string.IsNullOrEmpty(version) ? "unknown" : version;
        var gauge = _gauges.GetOrAdd(new AppReleaseKey(key.ProjectId, key.Name, normalizedVersion), static _ => new GaugeEntry());
        var current = AddClamped(ref gauge.Sockets, delta);
        if (delta > 0 && current > 0)
        {
            RecordPeak(key, normalizedVersion, current, isSocket: true);
        }
    }

    public (long Streams, long Sockets) GetActiveGauges(AppKey key, string? version = null)
    {
        long streams = 0;
        long sockets = 0;
        foreach (var (releaseKey, entry) in _gauges)
        {
            if (!string.Equals(releaseKey.ProjectId, key.ProjectId, StringComparison.Ordinal)
                || !string.Equals(releaseKey.App, key.Name, StringComparison.Ordinal))
            {
                continue;
            }

            if (version is not null && !string.Equals(releaseKey.Version, version, StringComparison.Ordinal))
            {
                continue;
            }

            streams += Volatile.Read(ref entry.Streams);
            sockets += Volatile.Read(ref entry.Sockets);
        }

        return (streams, sockets);
    }

    public Dictionary<string, (long Streams, long Sockets)> GetActiveGaugesByRelease(AppKey key, string? version = null)
    {
        var result = new Dictionary<string, (long Streams, long Sockets)>(StringComparer.Ordinal);
        foreach (var (releaseKey, entry) in _gauges)
        {
            if (!string.Equals(releaseKey.ProjectId, key.ProjectId, StringComparison.Ordinal)
                || !string.Equals(releaseKey.App, key.Name, StringComparison.Ordinal))
            {
                continue;
            }

            if (version is not null && !string.Equals(releaseKey.Version, version, StringComparison.Ordinal))
            {
                continue;
            }

            var streams = Volatile.Read(ref entry.Streams);
            var sockets = Volatile.Read(ref entry.Sockets);
            if (streams > 0 || sockets > 0)
            {
                result[releaseKey.Version] = (streams, sockets);
            }
        }

        return result;
    }

    public IReadOnlyList<AppMetricDelta> DrainDeltas()
    {
        Dictionary<string, Dictionary<string, List<Bucket>>> pending;
        var minute = AppMetricsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), AppMetricsWindow.MinuteStep);
        var cutoff = minute - StaleAfterSeconds;
        bool sweep;
        lock (_pendingGate)
        {
            sweep = minute != _lastSweep || _drainedStale;
            if (_pending.Count == 0 && !sweep)
            {
                return [];
            }

            _lastSweep = minute;
            _drainedStale = false;
            pending = _pending;
            _pending = new(StringComparer.Ordinal);
        }

        if (sweep)
        {
            Sweep(cutoff);
        }

        var drained = new List<AppMetricDelta>();
        var stale = false;
        foreach (var byApp in pending.Values)
        {
            foreach (var list in byApp.Values)
            {
                foreach (var bucket in list)
                {
                    Interlocked.Exchange(ref bucket.Queued, 0);
                    if (bucket.DrainTotals() is { } totals)
                    {
                        drained.Add(new AppMetricDelta(bucket.Key, totals));
                    }

                    stale |= bucket.Key.MinuteEpoch < cutoff;
                }
            }
        }

        if (stale)
        {
            lock (_pendingGate)
            {
                _drainedStale = true;
            }
        }

        return drained;
    }

    public IReadOnlyList<AppMetricDelta> SnapshotLiveDeltas(AppKey key, long fromEpoch, long toEpoch, string? version = null)
    {
        Bucket[] snapshotBuckets;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(key.ProjectId, out var byApp)
                || !byApp.TryGetValue(key.Name, out var list)
                || list.Count == 0)
            {
                return [];
            }

            snapshotBuckets = [.. list];
        }

        var deltas = new List<AppMetricDelta>(snapshotBuckets.Length);
        for (var i = 0; i < snapshotBuckets.Length; i++)
        {
            var bucket = snapshotBuckets[i];
            if (bucket.Key.MinuteEpoch < fromEpoch || bucket.Key.MinuteEpoch >= toEpoch)
            {
                continue;
            }

            if (version is not null && !string.Equals(bucket.Key.Version, version, StringComparison.Ordinal))
            {
                continue;
            }

            if (bucket.SnapshotTotals() is { } totals)
            {
                deltas.Add(new AppMetricDelta(bucket.Key, totals));
            }
        }

        return deltas;
    }

    public void Restore(IReadOnlyList<AppMetricDelta> deltas)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        var shardIndex = CurrentShard();
        for (var i = 0; i < deltas.Count; i++)
        {
            var delta = deltas[i];
            var bucket = ResolveSlow(delta.Key, shardIndex);
            if (bucket is null)
            {
                Interlocked.Add(ref _droppedRecords, delta.Totals.Requests);
                continue;
            }

            while (true)
            {
                if (Volatile.Read(ref bucket.Retired) != 0)
                {
                    bucket = ResolveSlow(delta.Key, shardIndex);
                    if (bucket is null)
                    {
                        Interlocked.Add(ref _droppedRecords, delta.Totals.Requests);
                        break;
                    }

                    continue;
                }

                ref var shard = ref bucket.Shards[shardIndex];
                Interlocked.Increment(ref shard.InFlight);
                if (Volatile.Read(ref bucket.Retired) != 0)
                {
                    Interlocked.Decrement(ref shard.InFlight);
                    continue;
                }

                try
                {
                    var t = delta.Totals;
                    if (t.Requests != 0) { Interlocked.Add(ref shard.Requests, t.Requests); }
                    if (t.ErrorsClient != 0) { Interlocked.Add(ref shard.ErrorsClient, t.ErrorsClient); }
                    if (t.ErrorsServer != 0) { Interlocked.Add(ref shard.ErrorsServer, t.ErrorsServer); }
                    if (t.ErrorsTimeout != 0) { Interlocked.Add(ref shard.ErrorsTimeout, t.ErrorsTimeout); }
                    if (t.ErrorsLimit != 0) { Interlocked.Add(ref shard.ErrorsLimit, t.ErrorsLimit); }
                    if (t.ErrorsFault != 0) { Interlocked.Add(ref shard.ErrorsFault, t.ErrorsFault); }
                    if (t.ErrorsOther != 0) { Interlocked.Add(ref shard.ErrorsOther, t.ErrorsOther); }
                    if (t.DurationSumUs != 0) { Interlocked.Add(ref shard.DurationSumUs, t.DurationSumUs); }
                    if (t.MaxDurationUs > 0) { UpdateMax(ref shard.MaxDurationUs, t.MaxDurationUs); }
                    if (t.ProcessorUs != 0) { Interlocked.Add(ref shard.ProcessorUs, t.ProcessorUs); }
                    if (t.BytesIn != 0) { Interlocked.Add(ref shard.BytesIn, t.BytesIn); }
                    if (t.BytesOut != 0) { Interlocked.Add(ref shard.BytesOut, t.BytesOut); }
                    if (t.PeakActiveStreams > 0) { UpdateMax(ref shard.PeakActiveStreams, t.PeakActiveStreams); }
                    if (t.PeakActiveSockets > 0) { UpdateMax(ref shard.PeakActiveSockets, t.PeakActiveSockets); }
                    if (t.BackgroundRuns != 0) { Interlocked.Add(ref shard.BackgroundRuns, (int)Math.Clamp(t.BackgroundRuns, int.MinValue, int.MaxValue)); }
                    if (t.BackgroundFailures != 0) { Interlocked.Add(ref shard.BackgroundFailures, (int)Math.Clamp(t.BackgroundFailures, int.MinValue, int.MaxValue)); }
                    if (t.DeadLetters != 0) { Interlocked.Add(ref shard.DeadLetters, (int)Math.Clamp(t.DeadLetters, int.MinValue, int.MaxValue)); }
                    var offset = shardIndex * AppDurationHistogram.BucketCount;
                    for (var h = 0; h < AppDurationHistogram.BucketCount; h++)
                    {
                        var count = t.Histogram[h];
                        if (count != 0)
                        {
                            Interlocked.Add(ref bucket.Histogram[offset + h], count);
                        }
                    }

                    if (Volatile.Read(ref bucket.Queued) == 0)
                    {
                        EnqueuePending(bucket);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref shard.InFlight);
                }

                break;
            }
        }
    }

    public IReadOnlyList<AppTrackedApp> ListActiveApps()
    {
        var seen = new HashSet<AppTrackedApp>();
        lock (_pendingGate)
        {
            foreach (var (projectId, byApp) in _pending)
            {
                foreach (var app in byApp.Keys)
                {
                    seen.Add(new AppTrackedApp(projectId, app));
                }
            }
        }

        foreach (var releaseKey in _gauges.Keys)
        {
            seen.Add(new AppTrackedApp(releaseKey.ProjectId, releaseKey.App));
        }

        return [.. seen];
    }

    private void RecordPeak(AppKey key, string version, long value, bool isSocket)
    {
        var minute = CurrentMinuteEpoch();
        var shardIndex = CurrentShard();
        var bucket = ResolveSlow(new AppMetricKey(minute, key.ProjectId, key.Name, version), shardIndex);
        if (bucket is null)
        {
            return;
        }

        ref var shard = ref bucket.Shards[shardIndex];
        Interlocked.Increment(ref shard.InFlight);
        try
        {
            if (isSocket)
            {
                UpdateMax(ref shard.PeakActiveSockets, value);
            }
            else
            {
                UpdateMax(ref shard.PeakActiveStreams, value);
            }

            if (Volatile.Read(ref bucket.Queued) == 0)
            {
                EnqueuePending(bucket);
            }
        }
        finally
        {
            Interlocked.Decrement(ref shard.InFlight);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long CurrentMinuteEpoch()
    {
        if (!_isSystemTime)
        {
            return AppMetricsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), AppMetricsWindow.MinuteStep);
        }

        var tick = Environment.TickCount64;
        var cachedTick = Volatile.Read(ref _cachedMinuteTick);
        if (cachedTick != long.MinValue && unchecked((ulong)(tick - cachedTick)) < MinuteCacheWindowMs)
        {
            return Volatile.Read(ref _cachedMinuteEpoch);
        }

        var minute = AppMetricsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), AppMetricsWindow.MinuteStep);
        Volatile.Write(ref _cachedMinuteEpoch, minute);
        Volatile.Write(ref _cachedMinuteTick, tick);
        return minute;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Bucket? ResolveFast(long minute, string projectId, string app, string version, int shardIndex)
    {
        var cached = Volatile.Read(ref _lastBuckets[shardIndex]);
        if (cached is not null
            && cached.Key.MinuteEpoch == minute
            && Volatile.Read(ref cached.Retired) == 0
            && ReferenceEquals(cached.Key.ProjectId, projectId)
            && ReferenceEquals(cached.Key.App, app)
            && ReferenceEquals(cached.Key.Version, version))
        {
            return cached;
        }

        return ResolveSlow(new AppMetricKey(minute, projectId, app, version), shardIndex);
    }

    private Bucket? ResolveSlow(in AppMetricKey key, int shardIndex)
    {
        if (_buckets.TryGetValue(key, out var existing))
        {
            Volatile.Write(ref _lastBuckets[shardIndex], existing);
            return existing;
        }

        if (!TrackRelease(key.ProjectId, key.App, key.Version))
        {
            return null;
        }

        if (Interlocked.Increment(ref _bucketCount) > config.MaxInflightBuckets)
        {
            Interlocked.Decrement(ref _bucketCount);
            return _buckets.TryGetValue(key, out var late) ? late : null;
        }

        var created = new Bucket(key);
        if (_buckets.TryAdd(key, created))
        {
            Volatile.Write(ref _lastBuckets[shardIndex], created);
            return created;
        }

        Interlocked.Decrement(ref _bucketCount);
        if (_buckets.TryGetValue(key, out var raced))
        {
            Volatile.Write(ref _lastBuckets[shardIndex], raced);
            return raced;
        }

        return null;
    }

    private bool TrackRelease(string projectId, string app, string version)
    {
        var appId = projectId + "\n" + app;
        var releases = _appReleases.GetOrAdd(appId, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        if (releases.ContainsKey(version))
        {
            return true;
        }

        if (releases.Count >= config.MaxTrackedReleasesPerApp)
        {
            return false;
        }

        releases.TryAdd(version, 0);
        return true;
    }

    private void EnqueuePending(Bucket bucket)
    {
        if (Interlocked.Exchange(ref bucket.Queued, 1) != 0)
        {
            return;
        }

        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(bucket.Key.ProjectId, out var byApp))
            {
                _pending[bucket.Key.ProjectId] = byApp = new(StringComparer.Ordinal);
            }

            if (!byApp.TryGetValue(bucket.Key.App, out var list))
            {
                byApp[bucket.Key.App] = list = [];
            }

            list.Add(bucket);
        }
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
                && _buckets.TryRemove(new KeyValuePair<AppMetricKey, Bucket>(key, bucket)))
            {
                Interlocked.Decrement(ref _bucketCount);
                for (var i = 0; i < _lastBuckets.Length; i++)
                {
                    if (ReferenceEquals(Volatile.Read(ref _lastBuckets[i]), bucket))
                    {
                        Volatile.Write(ref _lastBuckets[i], null);
                    }
                }
            }
            else
            {
                Volatile.Write(ref bucket.Retired, 0);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    private static long AddClamped(ref long target, long delta)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            var next = Math.Max(0, current + delta);
            if (Interlocked.CompareExchange(ref target, next, current) == current)
            {
                return next;
            }
        }
    }
}
