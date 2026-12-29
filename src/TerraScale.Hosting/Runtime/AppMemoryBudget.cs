namespace TerraScale.Hosting;

public sealed class AppMemoryBudget
{
    public const string MemoryLimitMbEnv = "TS_APPS_MEMORY_LIMIT_MB";
    public const long MinBudgetBytes = 128L * 1024 * 1024;
    public const long MaxDefaultBudgetBytes = 8L * 1024 * 1024 * 1024;
    public const double DatabaseShare = 0.50;
    public const double DefaultAppShare = 0.40;
    private const double DefaultCacheShare = 0.40;
    private const double DefaultAppCacheShare = 0.35;
    private const double DefaultProjectCacheShare = 0.60;
    private const double DefaultSoftCeilingRatio = 0.75;
    private const double DefaultHardCeilingRatio = 0.85;
    private const double SpeculativeHeadroomRatio = 0.70;

    private static readonly Lazy<AppMemoryBudget> SharedDefault = new(static () => CreateFromEnvironment(), LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly TimeProvider _time;
    private readonly Func<bool, long> _readCurrentMemoryBytes;
    private readonly Lock _gate = new();
    private readonly List<ReclaimerRegistration> _reclaimers = [];
    private readonly LinkedList<MemoryWaiter> _waiters = new();
    private readonly Dictionary<AppKey, long> _appCacheBytes = [];
    private readonly Dictionary<string, long> _projectCacheBytes = new(StringComparer.Ordinal);
    private long _cacheBytes;
    private long _activeExecutionBytes;
    private long _activeCompileBytes;

    public AppMemoryBudget(
        long totalMemoryBytes,
        long totalBudgetBytes = 0,
        long cacheBudgetBytes = 0,
        long softCgroupCeilingBytes = 0,
        long hardCgroupCeilingBytes = 0,
        TimeProvider? time = null,
        Func<long>? readCurrentMemoryBytes = null,
        long maxAppCacheBytes = 0,
        long maxProjectCacheBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalMemoryBytes);

        _time = time ?? TimeProvider.System;
        _readCurrentMemoryBytes = readCurrentMemoryBytes is not null
            ? _ => readCurrentMemoryBytes()
            : RuntimeLimits.ReadCurrentMemoryBytes;
        TotalMemoryBytes = totalMemoryBytes;
        DatabaseReserveBytes = (long)(totalMemoryBytes * DatabaseShare);

        var maxDerivedBudget = Math.Max(MinBudgetBytes, totalMemoryBytes - DatabaseReserveBytes);
        var defaultBudget = Math.Clamp((long)(totalMemoryBytes * DefaultAppShare), MinBudgetBytes, Math.Min(maxDerivedBudget, MaxDefaultBudgetBytes));
        TotalBudgetBytes = totalBudgetBytes > 0
            ? Math.Max(MinBudgetBytes, Math.Min(totalBudgetBytes, totalMemoryBytes))
            : defaultBudget;

        CacheBudgetBytes = cacheBudgetBytes > 0
            ? Math.Clamp(cacheBudgetBytes, 32L * 1024 * 1024, TotalBudgetBytes)
            : Math.Max(64L * 1024 * 1024, (long)(TotalBudgetBytes * DefaultCacheShare));

        MaxAppCacheBytes = maxAppCacheBytes > 0
            ? Math.Clamp(maxAppCacheBytes, 16L * 1024 * 1024, CacheBudgetBytes)
            : Math.Clamp((long)(CacheBudgetBytes * DefaultAppCacheShare), 32L * 1024 * 1024, CacheBudgetBytes);

        MaxProjectCacheBytes = maxProjectCacheBytes > 0
            ? Math.Clamp(maxProjectCacheBytes, MaxAppCacheBytes, CacheBudgetBytes)
            : Math.Clamp((long)(CacheBudgetBytes * DefaultProjectCacheShare), MaxAppCacheBytes, CacheBudgetBytes);

        SoftCgroupCeilingBytes = softCgroupCeilingBytes > 0
            ? softCgroupCeilingBytes
            : (long)(totalMemoryBytes * DefaultSoftCeilingRatio);

        HardCgroupCeilingBytes = hardCgroupCeilingBytes > 0
            ? hardCgroupCeilingBytes
            : (long)(totalMemoryBytes * DefaultHardCeilingRatio);
    }

    public static AppMemoryBudget Default => SharedDefault.Value;

    public long TotalMemoryBytes { get; }

    public long DatabaseReserveBytes { get; }

    public long TotalBudgetBytes { get; }

    public long CacheBudgetBytes { get; }

    public long MaxAppCacheBytes { get; }

    public long MaxProjectCacheBytes { get; }

    public long SoftCgroupCeilingBytes { get; }

    public long HardCgroupCeilingBytes { get; }

    public bool IsMemoryShort => IsUnderPressure();

    public long CacheBytes
    {
        get
        {
            lock (_gate)
            {
                return _cacheBytes;
            }
        }
    }

    public long ActiveExecutionBytes
    {
        get
        {
            lock (_gate)
            {
                return _activeExecutionBytes;
            }
        }
    }

    public long ActiveCompileBytes
    {
        get
        {
            lock (_gate)
            {
                return _activeCompileBytes;
            }
        }
    }

    public long TotalUsedBytes
    {
        get
        {
            lock (_gate)
            {
                return _cacheBytes + _activeExecutionBytes + _activeCompileBytes;
            }
        }
    }

    public static AppMemoryBudget CreateFromEnvironment(TimeProvider? time = null)
    {
        var limits = RuntimeLimits.Current;
        var overrideMb = RuntimeLimits.ReadOptionalEnvLong(MemoryLimitMbEnv, 128, 65536);
        var overrideBytes = overrideMb is { } mb ? mb * 1024L * 1024L : 0L;
        return new AppMemoryBudget(limits.TotalMemoryBytes, totalBudgetBytes: overrideBytes, time: time);
    }

    public static long EstimateCompiledModuleBytes(int rawWasmBytes)
    {
        var safe = Math.Max(0, rawWasmBytes);
        return Math.Clamp(Math.Max(512L * 1024, (long)safe * 3L), 512L * 1024, 128L * 1024 * 1024);
    }

    public static long EstimateIdleInstanceBytes(int rawWasmBytes, int memoryMb)
    {
        var safe = Math.Max(0, rawWasmBytes);
        var limitCap = Math.Max(512L * 1024, Math.Min(4L * 1024 * 1024, (long)Math.Max(1, memoryMb) * 1024L * 1024L / 8L));
        return Math.Clamp(Math.Max(256L * 1024, (long)safe / 2L), 256L * 1024, limitCap);
    }

    public long EstimateCompileScratchBytes(int rawWasmBytes)
    {
        var safe = Math.Max(0, rawWasmBytes);
        var cap = Math.Max(64L * 1024 * 1024, TotalBudgetBytes * 3L / 4L);
        return Math.Clamp(Math.Max(32L * 1024 * 1024, (long)safe * 56L), 32L * 1024 * 1024, cap);
    }

    public static long EstimateExecutionBytes(int memoryMb) =>
        (long)Math.Max(1, memoryMb) * 1024L * 1024L;

    public long GetAppUsageBytes(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            return _appCacheBytes.GetValueOrDefault(key);
        }
    }

    public long GetProjectUsageBytes(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        lock (_gate)
        {
            return _projectCacheBytes.GetValueOrDefault(projectId);
        }
    }

    public long AvailableForApp(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            var appFree = Math.Max(0, MaxAppCacheBytes - _appCacheBytes.GetValueOrDefault(key));
            var projectFree = Math.Max(0, MaxProjectCacheBytes - _projectCacheBytes.GetValueOrDefault(key.ProjectId));
            var cacheFree = Math.Max(0, CacheBudgetBytes - _cacheBytes);
            var totalFree = Math.Max(0, TotalBudgetBytes - (_cacheBytes + _activeExecutionBytes + _activeCompileBytes));
            return Math.Min(Math.Min(appFree, projectFree), Math.Min(cacheFree, totalFree));
        }
    }

    public IDisposable RegisterReclaimer(Func<long, bool, long> reclaimer)
    {
        ArgumentNullException.ThrowIfNull(reclaimer);
        var registration = new ReclaimerRegistration(this, reclaimer);
        lock (_gate)
        {
            _reclaimers.Add(registration);
        }

        return registration;
    }

    public bool TryReserve(AppKey key, long bytes, bool allowReclaim = true)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (bytes <= 0)
        {
            return true;
        }

        if (TryReserveForKeyFast(key, bytes, forceSample: false, out var shareBlocked))
        {
            return true;
        }

        if (!allowReclaim || shareBlocked)
        {
            return false;
        }

        Reclaim(bytes, aggressive: false);
        return TryReserveForKeyFast(key, bytes, forceSample: true, out _);
    }

    public bool TryReserveSpeculative(AppKey key, long bytes)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (bytes <= 0)
        {
            return true;
        }

        var currentMem = _readCurrentMemoryBytes(false);
        if (currentMem >= SoftCgroupCeilingBytes)
        {
            return false;
        }

        var cacheCap = (long)(CacheBudgetBytes * SpeculativeHeadroomRatio);
        var totalCap = (long)(TotalBudgetBytes * SpeculativeHeadroomRatio);
        lock (_gate)
        {
            var appUsed = _appCacheBytes.GetValueOrDefault(key);
            if (appUsed + bytes > MaxAppCacheBytes)
            {
                return false;
            }

            var projUsed = _projectCacheBytes.GetValueOrDefault(key.ProjectId);
            if (projUsed + bytes > MaxProjectCacheBytes)
            {
                return false;
            }

            if (_cacheBytes + bytes > cacheCap)
            {
                return false;
            }

            if (_cacheBytes + _activeExecutionBytes + _activeCompileBytes + bytes > totalCap)
            {
                return false;
            }

            _cacheBytes += bytes;
            _appCacheBytes[key] = appUsed + bytes;
            _projectCacheBytes[key.ProjectId] = projUsed + bytes;
            return true;
        }
    }

    public bool TryAdjust(AppKey key, long previousBytes, long newBytes)
    {
        ArgumentNullException.ThrowIfNull(key);
        var prev = Math.Max(0, previousBytes);
        var next = Math.Max(0, newBytes);
        if (next == prev)
        {
            return true;
        }

        if (next < prev)
        {
            Release(key, prev - next);
            return true;
        }

        return TryReserve(key, next - prev, allowReclaim: false);
    }

    public void Release(AppKey key, long bytes)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (bytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _cacheBytes = Math.Max(0, _cacheBytes - bytes);
            if (_appCacheBytes.TryGetValue(key, out var appUsed))
            {
                var remaining = appUsed - bytes;
                if (remaining <= 0)
                {
                    _appCacheBytes.Remove(key);
                }
                else
                {
                    _appCacheBytes[key] = remaining;
                }
            }

            if (_projectCacheBytes.TryGetValue(key.ProjectId, out var projUsed))
            {
                var remaining = projUsed - bytes;
                if (remaining <= 0)
                {
                    _projectCacheBytes.Remove(key.ProjectId);
                }
                else
                {
                    _projectCacheBytes[key.ProjectId] = remaining;
                }
            }
        }

        WakeWaiters();
    }

    public bool TryReserveCache(long bytes, bool allowReclaim = true)
    {
        if (bytes <= 0)
        {
            return true;
        }

        if (TryReserveCacheFast(bytes, forceSample: false))
        {
            return true;
        }

        if (!allowReclaim)
        {
            return false;
        }

        Reclaim(bytes, aggressive: true);
        return TryReserveCacheFast(bytes, forceSample: true);
    }

    public bool TryReserveSpeculative(long bytes)
    {
        if (bytes <= 0)
        {
            return true;
        }

        var currentMem = _readCurrentMemoryBytes(false);
        if (currentMem >= SoftCgroupCeilingBytes)
        {
            return false;
        }

        var cacheCap = (long)(CacheBudgetBytes * SpeculativeHeadroomRatio);
        var totalCap = (long)(TotalBudgetBytes * SpeculativeHeadroomRatio);
        lock (_gate)
        {
            if (_cacheBytes + bytes > cacheCap)
            {
                return false;
            }

            if (_cacheBytes + _activeExecutionBytes + _activeCompileBytes + bytes > totalCap)
            {
                return false;
            }

            _cacheBytes += bytes;
            return true;
        }
    }

    public void ReleaseCache(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _cacheBytes = Math.Max(0, _cacheBytes - bytes);
        }

        WakeWaiters();
    }

    public bool IsUnderPressure() =>
        _readCurrentMemoryBytes(false) >= SoftCgroupCeilingBytes
        || TotalUsedBytes >= (long)(TotalBudgetBytes * DefaultSoftCeilingRatio);

    internal ValueTask<MemoryLease?> AcquireExecutionAsync(long bytes, TimeSpan maxWait, CancellationToken ct) =>
        AcquireActiveAsync(bytes, isCompile: false, maxWait, ct);

    internal ValueTask<MemoryLease?> AcquireCompileAsync(long bytes, TimeSpan maxWait, CancellationToken ct) =>
        AcquireActiveAsync(bytes, isCompile: true, maxWait, ct);

    private async ValueTask<MemoryLease?> AcquireActiveAsync(long bytes, bool isCompile, TimeSpan maxWait, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var charge = Math.Max(0, bytes);
        if (charge > TotalBudgetBytes || charge > HardCgroupCeilingBytes)
        {
            return null;
        }

        if (charge == 0)
        {
            return new MemoryLease(this, 0, isCompile);
        }

        if (TryReserveActive(charge, isCompile, out var blockedByCeiling))
        {
            return new MemoryLease(this, charge, isCompile);
        }

        long shortage;
        lock (_gate)
        {
            shortage = Math.Min(_cacheBytes, Math.Max(0, _cacheBytes + _activeExecutionBytes + _activeCompileBytes + charge - TotalBudgetBytes));
        }

        if (shortage > 0)
        {
            Reclaim(shortage, aggressive: false);
        }

        if (TryReserveActive(charge, isCompile, out blockedByCeiling))
        {
            return new MemoryLease(this, charge, isCompile);
        }

        if (maxWait <= TimeSpan.Zero)
        {
            return null;
        }

        var waiter = new MemoryWaiter(this, charge, isCompile);
        lock (_gate)
        {
            if (!blockedByCeiling && TryReserveActiveLocked(charge, isCompile))
            {
                return new MemoryLease(this, charge, isCompile);
            }

            waiter.Node = _waiters.AddLast(waiter);
        }

        using var timer = _time.CreateTimer(static state => ((MemoryWaiter)state!).Expire(), waiter, maxWait, Timeout.InfiniteTimeSpan);
        using var reg = ct.UnsafeRegister(static (state, token) => ((MemoryWaiter)state!).Cancel(token), waiter);
        return await waiter.Task.ConfigureAwait(false);
    }

    private bool TryReserveForKeyFast(AppKey key, long bytes, bool forceSample, out bool shareBlocked)
    {
        shareBlocked = false;
        var currentMem = _readCurrentMemoryBytes(forceSample);
        if (currentMem + bytes > HardCgroupCeilingBytes)
        {
            return false;
        }

        lock (_gate)
        {
            var appUsed = _appCacheBytes.GetValueOrDefault(key);
            if (appUsed + bytes > MaxAppCacheBytes)
            {
                shareBlocked = true;
                return false;
            }

            var projUsed = _projectCacheBytes.GetValueOrDefault(key.ProjectId);
            if (projUsed + bytes > MaxProjectCacheBytes)
            {
                shareBlocked = true;
                return false;
            }

            if (_cacheBytes + bytes > CacheBudgetBytes)
            {
                return false;
            }

            if (_cacheBytes + _activeExecutionBytes + _activeCompileBytes + bytes > TotalBudgetBytes)
            {
                return false;
            }

            _cacheBytes += bytes;
            _appCacheBytes[key] = appUsed + bytes;
            _projectCacheBytes[key.ProjectId] = projUsed + bytes;
            return true;
        }
    }

    private bool TryReserveCacheFast(long bytes, bool forceSample)
    {
        var currentMem = _readCurrentMemoryBytes(forceSample);
        if (currentMem + bytes > HardCgroupCeilingBytes)
        {
            return false;
        }

        lock (_gate)
        {
            if (_cacheBytes + bytes > CacheBudgetBytes)
            {
                return false;
            }

            if (_cacheBytes + _activeExecutionBytes + _activeCompileBytes + bytes > TotalBudgetBytes)
            {
                return false;
            }

            _cacheBytes += bytes;
            return true;
        }
    }

    private bool TryReserveActive(long bytes, bool isCompile, out bool blockedByCeiling)
    {
        blockedByCeiling = false;
        var currentMem = _readCurrentMemoryBytes(false);
        if (currentMem > HardCgroupCeilingBytes - bytes)
        {
            Reclaim(bytes, aggressive: currentMem >= HardCgroupCeilingBytes);
            currentMem = _readCurrentMemoryBytes(true);
            if (currentMem > HardCgroupCeilingBytes - bytes)
            {
                blockedByCeiling = true;
                return false;
            }
        }

        lock (_gate)
        {
            return TryReserveActiveLocked(bytes, isCompile);
        }
    }

    private bool TryReserveActiveLocked(long bytes, bool isCompile)
    {
        var active = _activeExecutionBytes + _activeCompileBytes;
        if (_cacheBytes + active > TotalBudgetBytes - bytes
            || _readCurrentMemoryBytes(false) > HardCgroupCeilingBytes - active - bytes)
        {
            return false;
        }

        if (isCompile)
        {
            _activeCompileBytes += bytes;
        }
        else
        {
            _activeExecutionBytes += bytes;
        }

        return true;
    }

    private void ReleaseActive(long bytes, bool isCompile)
    {
        if (bytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            if (isCompile)
            {
                _activeCompileBytes = Math.Max(0, _activeCompileBytes - bytes);
            }
            else
            {
                _activeExecutionBytes = Math.Max(0, _activeExecutionBytes - bytes);
            }
        }

        if (isCompile || bytes >= 64L * 1024 * 1024 || _readCurrentMemoryBytes(false) >= SoftCgroupCeilingBytes)
        {
            NativeMemoryTuning.TryTrim(force: isCompile);
        }

        WakeWaiters();
    }

    private long Reclaim(long neededBytes, bool aggressive)
    {
        Func<long, bool, long>[] snapshot;
        lock (_gate)
        {
            if (_reclaimers.Count == 0)
            {
                return 0;
            }

            snapshot = new Func<long, bool, long>[_reclaimers.Count];
            for (var i = 0; i < _reclaimers.Count; i++)
            {
                snapshot[i] = _reclaimers[i].Callback;
            }
        }

        long freed = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            try
            {
                freed += snapshot[i](Math.Max(0, neededBytes - freed), aggressive);
                if (!aggressive && freed >= neededBytes)
                {
                    break;
                }
            }
            catch (Exception)
            {
            }
        }

        if (freed > 0 || aggressive)
        {
            NativeMemoryTuning.TryTrim(force: true);
        }

        return freed;
    }

    private void WakeWaiters()
    {
        bool hasWaiters;
        lock (_gate)
        {
            hasWaiters = _waiters.Count > 0;
        }

        if (!hasWaiters)
        {
            return;
        }

        var currentMem = _readCurrentMemoryBytes(true);
        if (currentMem >= HardCgroupCeilingBytes)
        {
            return;
        }

        List<(MemoryWaiter Waiter, MemoryLease Lease)>? granted = null;
        lock (_gate)
        {
            var node = _waiters.First;
            while (node is not null)
            {
                var next = node.Next;
                var waiter = node.Value;
                if (TryReserveActiveLocked(waiter.Bytes, waiter.IsCompile))
                {
                    _waiters.Remove(node);
                    waiter.Node = null;
                    granted ??= [];
                    granted.Add((waiter, new MemoryLease(this, waiter.Bytes, waiter.IsCompile)));
                }

                node = next;
            }
        }

        if (granted is not null)
        {
            for (var i = 0; i < granted.Count; i++)
            {
                granted[i].Waiter.Grant(granted[i].Lease);
            }
        }
    }

    private bool TryRemoveWaiter(MemoryWaiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Node is null)
            {
                return false;
            }

            _waiters.Remove(waiter.Node);
            waiter.Node = null;
            return true;
        }
    }

    private void Unregister(ReclaimerRegistration registration)
    {
        lock (_gate)
        {
            _reclaimers.Remove(registration);
        }
    }

    internal sealed class MemoryLease(AppMemoryBudget owner, long bytes, bool isCompile) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseActive(bytes, isCompile);
            }
        }
    }

    private sealed class ReclaimerRegistration(AppMemoryBudget owner, Func<long, bool, long> callback) : IDisposable
    {
        private int _disposed;

        public Func<long, bool, long> Callback { get; } = callback;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unregister(this);
            }
        }
    }

    private sealed class MemoryWaiter(AppMemoryBudget owner, long bytes, bool isCompile)
    {
        private readonly TaskCompletionSource<MemoryLease?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Bytes { get; } = bytes;
        public bool IsCompile { get; } = isCompile;
        public LinkedListNode<MemoryWaiter>? Node { get; set; }
        public Task<MemoryLease?> Task => _completion.Task;

        public void Grant(MemoryLease lease) => _completion.TrySetResult(lease);

        public void Expire()
        {
            if (owner.TryRemoveWaiter(this))
            {
                _completion.TrySetResult(null);
            }
        }

        public void Cancel(CancellationToken token)
        {
            if (owner.TryRemoveWaiter(this))
            {
                _completion.TrySetCanceled(token);
            }
        }
    }
}
