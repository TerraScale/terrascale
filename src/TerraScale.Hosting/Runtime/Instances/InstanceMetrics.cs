namespace TerraScale.Hosting;

internal sealed class AppInstanceMetrics(AppKey key)
{
    private int _instancesNow;
    private int _idleNow;
    private int _busyNow;
    private int _warmStandbyNow;
    private readonly Lock _sampleGate = new();
    private readonly long[] _recentStarts = new long[256];
    private int _cursor;
    private long _misses;
    private long _starts;
    private long _startFailures;
    private long _hits;
    private long _freshFallbacks;
    private long _evictionsIdle;
    private long _evictionsAge;
    private long _evictionsMemory;
    private long _evictionsDeploy;
    private long _evictionsShutdown;
    private long _evictionsEvicted;
    private long _evictionsFault;
    private long _evictionsMemoryLimit;
    private long _totalStartMicros;
    private long _startSamples;
    private long _lastStartMicros;
    private long _maxStartMicros;
    private long _memoryBytes;

    public AppKey Key { get; } = key;

    public void OnInstanceAdded(bool isStandby)
    {
        Interlocked.Increment(ref _instancesNow);
        if (isStandby)
        {
            Interlocked.Increment(ref _warmStandbyNow);
        }
    }

    public void OnStandbyPromoted() =>
        Interlocked.Decrement(ref _warmStandbyNow);

    public void OnStandbyRemoved()
    {
        Interlocked.Decrement(ref _warmStandbyNow);
        Interlocked.Decrement(ref _instancesNow);
    }

    public void OnInstanceRemoved() =>
        Interlocked.Decrement(ref _instancesNow);

    public void OnEnteredBusy(bool fromIdle)
    {
        if (fromIdle)
        {
            Interlocked.Decrement(ref _idleNow);
        }

        Interlocked.Increment(ref _busyNow);
    }

    public void OnLeftBusy(bool toIdle)
    {
        Interlocked.Decrement(ref _busyNow);
        if (toIdle)
        {
            Interlocked.Increment(ref _idleNow);
        }
    }

    public void OnIdleEntered() =>
        Interlocked.Increment(ref _idleNow);

    public void OnIdleRemoved() =>
        Interlocked.Decrement(ref _idleNow);

    public void RecordStart(long durationMicros)
    {
        var safe = Math.Max(0, durationMicros);
        Interlocked.Increment(ref _starts);
        lock (_sampleGate)
        {
            _recentStarts[_cursor] = safe;
            _cursor = (_cursor + 1) % _recentStarts.Length;
            _startSamples++;
        }
        Interlocked.Add(ref _totalStartMicros, safe);
        Volatile.Write(ref _lastStartMicros, safe);

        var currentMax = Volatile.Read(ref _maxStartMicros);
        while (safe > currentMax)
        {
            var prev = Interlocked.CompareExchange(ref _maxStartMicros, safe, currentMax);
            if (prev == currentMax)
            {
                break;
            }

            currentMax = prev;
        }
    }

    public void RecordStartFailure() =>
        Interlocked.Increment(ref _startFailures);

    public void RecordMiss() => Interlocked.Increment(ref _misses);

    public void RecordHit() =>
        Interlocked.Increment(ref _hits);

    public void RecordFreshFallback() =>
        Interlocked.Increment(ref _freshFallbacks);

    public void RecordEviction(AppInstanceEvictionReason reason)
    {
        switch (reason)
        {
            case AppInstanceEvictionReason.Idle:
                Interlocked.Increment(ref _evictionsIdle);
                break;
            case AppInstanceEvictionReason.Age:
                Interlocked.Increment(ref _evictionsAge);
                break;
            case AppInstanceEvictionReason.Memory:
                Interlocked.Increment(ref _evictionsMemory);
                break;
            case AppInstanceEvictionReason.Deploy:
                Interlocked.Increment(ref _evictionsDeploy);
                break;
            case AppInstanceEvictionReason.Shutdown:
                Interlocked.Increment(ref _evictionsShutdown);
                break;
            case AppInstanceEvictionReason.Evicted:
                Interlocked.Increment(ref _evictionsEvicted);
                break;
            case AppInstanceEvictionReason.Fault:
                Interlocked.Increment(ref _evictionsFault);
                break;
            case AppInstanceEvictionReason.MemoryLimit:
                Interlocked.Increment(ref _evictionsMemoryLimit);
                break;
        }
    }

    public void AdjustMemoryBytes(long delta)
    {
        if (delta == 0)
        {
            return;
        }

        var next = Interlocked.Add(ref _memoryBytes, delta);
        if (next < 0)
        {
            Interlocked.CompareExchange(ref _memoryBytes, 0, next);
        }
    }

    public AppInstanceMetricsSnapshot Snapshot()
    {
        long[] recent;
        long samples;
        lock (_sampleGate)
        {
            samples = _startSamples;
            recent = _recentStarts[..(int)Math.Min(samples, _recentStarts.Length)];
        }

        Array.Sort(recent);
        var hits = Volatile.Read(ref _hits);
        return new AppInstanceMetricsSnapshot(
            Key,
            Math.Max(0, Volatile.Read(ref _instancesNow)),
            Math.Max(0, Volatile.Read(ref _idleNow)),
            Math.Max(0, Volatile.Read(ref _busyNow)),
            Math.Max(0, Volatile.Read(ref _warmStandbyNow)),
            Volatile.Read(ref _starts),
            Volatile.Read(ref _startFailures),
            hits,
            Volatile.Read(ref _freshFallbacks),
            Volatile.Read(ref _evictionsIdle),
            Volatile.Read(ref _evictionsAge),
            Volatile.Read(ref _evictionsMemory),
            Volatile.Read(ref _evictionsDeploy),
            Volatile.Read(ref _evictionsShutdown),
            Volatile.Read(ref _evictionsEvicted),
            Volatile.Read(ref _evictionsFault),
            Volatile.Read(ref _evictionsMemoryLimit),
            Volatile.Read(ref _totalStartMicros),
            samples,
            Volatile.Read(ref _lastStartMicros),
            Volatile.Read(ref _maxStartMicros),
            Math.Max(0, Volatile.Read(ref _memoryBytes)))
        {
            Calls = hits + Volatile.Read(ref _misses),
            StartP50Micros = recent.Length == 0 ? null : recent[(recent.Length - 1) / 2],
            StartP95Micros = recent.Length == 0 ? null : recent[((recent.Length * 95) - 1) / 100],
        };
    }
}
