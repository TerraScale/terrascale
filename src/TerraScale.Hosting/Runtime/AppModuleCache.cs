using System.Security.Cryptography;

namespace TerraScale.Hosting;

public delegate AppModuleResult AppModuleCompile(byte[] module, AppModuleSource source);

internal readonly union AppCachedModuleResult(AppCachedModule, HostingError);

internal readonly record struct AppModuleCacheKey(
    AppKey App,
    string ModuleSha256,
    AppManifestLimits Limits,
    string Version,
    AppInstanceConfig Instances,
    bool TenancyRequired);

internal sealed class AppCachedModule
{
    private readonly AppMemoryBudget _memoryBudget;
    private readonly long _cacheChargeBytes;
    private int _references = 1;
    private int _evicted;

    public AppCachedModule(
        AppModuleCacheKey cacheKey,
        IAppModule module,
        int moduleBytes,
        long cacheChargeBytes,
        AppModuleSource source,
        AppInstanceManager manager,
        AppMemoryBudget memoryBudget)
    {
        CacheKey = cacheKey;
        Module = module;
        ModuleBytes = moduleBytes;
        _cacheChargeBytes = Math.Max(0, cacheChargeBytes);
        _memoryBudget = memoryBudget;
        Source = source;
        Manager = manager;
        IdleChargeBytes = AppMemoryBudget.EstimateIdleInstanceBytes(moduleBytes, cacheKey.Limits.MemoryMb);
    }

    public AppModuleSource Source { get; }

    public AppInstanceManager Manager { get; }

    public long IdleChargeBytes { get; }

    public AppModuleCacheKey CacheKey { get; }

    public IAppModule Module { get; }

    public int ModuleBytes { get; }

    public long CacheChargeBytes => _cacheChargeBytes;

    public bool TryAcquireForCall()
    {
        while (true)
        {
            var current = Volatile.Read(ref _references);
            if (current == 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public bool TryAcquireForRefill()
    {
        while (true)
        {
            if (Volatile.Read(ref _evicted) != 0)
            {
                return false;
            }

            var current = Volatile.Read(ref _references);
            if (current == 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void MarkEvicted()
    {
        Interlocked.Exchange(ref _evicted, 1);
        Manager.OnModuleEvicted(Module);
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0)
        {
            return;
        }

        try
        {
            Module.Dispose();
        }
        finally
        {
            if (_cacheChargeBytes > 0)
            {
                _memoryBudget.Release(CacheKey.App, _cacheChargeBytes);
            }

            NativeMemoryTuning.TryTrim();
        }
    }
}

public sealed partial class AppModuleCache : IAsyncDisposable, IDisposable
{
    public const int DefaultMaxEntries = 64;
    public const long DefaultMaxTotalBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan DefaultCompileMemoryWait = TimeSpan.FromSeconds(15);

    private readonly IAppBlobs _blobs;
    private readonly AppModuleCompile _compile;
    private readonly AppMemoryBudget _memoryBudget;
    private readonly IDisposable _reclaimer;
    private readonly int _maxEntries;
    private readonly long _maxTotalBytes;
    private readonly SemaphoreSlim _compileGate;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<AppModuleCacheKey, LinkedListNode<AppCachedModule>> _cache = [];
    private readonly LinkedList<AppCachedModule> _lru = new();
    private readonly Dictionary<AppModuleCacheKey, LoadFlight> _loading = [];
    private long _totalBytes;
    private bool _disposed;

    private readonly bool _ownsManager;

    public AppInstanceManager Instances { get; }

    public AppModuleCache(
        IAppBlobs blobs,
        AppModuleCompile compile,
        int maxEntries = DefaultMaxEntries,
        long maxTotalBytes = DefaultMaxTotalBytes,
        int maxParallelCompiles = 0,
        AppMemoryBudget? memoryBudget = null,
        AppInstanceManager? instances = null)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(compile);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes);

        _blobs = blobs;
        _compile = compile;
        _memoryBudget = memoryBudget ?? AppMemoryBudget.Default;
        _ownsManager = instances is null;
        Instances = instances ?? new AppInstanceManager(_memoryBudget);
        _maxEntries = maxEntries;
        _maxTotalBytes = maxTotalBytes == DefaultMaxTotalBytes
            ? Math.Min(maxTotalBytes, _memoryBudget.CacheBudgetBytes)
            : maxTotalBytes;
        var parallelCompiles = maxParallelCompiles > 0
            ? maxParallelCompiles
            : ComputeDefaultMaxParallelCompiles();
        _compileGate = new SemaphoreSlim(parallelCompiles, parallelCompiles);
        _reclaimer = _memoryBudget.RegisterReclaimer(ReclaimMemory);
    }

    public static int ComputeDefaultMaxParallelCompiles()
    {
        var limits = RuntimeLimits.Current;
        if (limits.EffectiveCores <= 2 || limits.TotalMemoryBytes <= 3L * 1024 * 1024 * 1024)
        {
            return 1;
        }

        return Math.Clamp(limits.EffectiveCores / 2, 1, 4);
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _cache.Count;
            }
        }
    }

    public long TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    public async ValueTask<HostingResult> WarmAsync(AppModuleSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var acquired = await AcquireAsync(source, cancellationToken).ConfigureAwait(false);
        return acquired switch
        {
            AppCachedModule entry => await WarmEntryAsync(entry, cancellationToken).ConfigureAwait(false),
            HostingError error => error,
        };
    }

    private static async ValueTask<HostingResult> WarmEntryAsync(AppCachedModule entry, CancellationToken cancellationToken)
    {
        try
        {
            await entry.Manager.WarmAsync(entry.Source, entry.Module, entry.IdleChargeBytes, entry.TryAcquireForRefill, entry.Release, cancellationToken).ConfigureAwait(false);
            return new HostingSuccess();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return HostingError.Failed();
        }
        finally
        {
            entry.Release();
        }
    }

    internal async ValueTask<AppCachedModuleResult> AcquireAsync(AppModuleSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryNormalizeDigest(source.ModuleSha256, out var sha256))
        {
            return HostingError.Invalid("The application module digest is invalid.");
        }

        var cacheKey = new AppModuleCacheKey(
            source.Key,
            sha256,
            source.Manifest.Limits,
            source.Version,
            source.Manifest.EffectiveInstances,
            source.Manifest.Tenancy?.Required == true);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            LoadFlight? flight = null;
            AppCachedModule? staleToRelease = null;
            var startFlight = false;
            var shutdownToken = CancellationToken.None;

            lock (_gate)
            {
                if (_disposed)
                {
                    return HostingError.Busy();
                }

                if (_cache.TryGetValue(cacheKey, out var node))
                {
                    if (node.Value.TryAcquireForCall())
                    {
                        _lru.Remove(node);
                        _lru.AddFirst(node);
                        return node.Value;
                    }

                    staleToRelease = node.Value;
                    _cache.Remove(cacheKey);
                    _lru.Remove(node);
                    _totalBytes -= node.Value.ModuleBytes;
                }

                if (!_loading.TryGetValue(cacheKey, out flight))
                {
                    if (_loading.Count >= _maxEntries)
                    {
                        return HostingError.Busy();
                    }

                    flight = new LoadFlight();
                    _loading.Add(cacheKey, flight);
                    shutdownToken = _shutdown.Token;
                    startFlight = true;
                }
            }

            staleToRelease?.Release();

            if (startFlight)
            {
                _ = Task.Run(() => RunFlightAsync(cacheKey, sha256, source, flight, shutdownToken), CancellationToken.None);
            }

            var outcome = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var resolved = outcome switch
            {
                AppCachedModule ready when ready.TryAcquireForCall() => (AppCachedModuleResult?)ready,
                AppCachedModule => null,
                HostingError error => error,
            };

            if (resolved is { } result)
            {
                return result;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        List<AppCachedModule>? entries = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_lru.Count > 0)
            {
                entries = new List<AppCachedModule>(_lru.Count);
                foreach (var entry in _lru)
                {
                    entries.Add(entry);
                }

                _cache.Clear();
                _lru.Clear();
                _totalBytes = 0;
            }
        }

        _reclaimer.Dispose();
        _shutdown.Cancel();
        if (_ownsManager)
        {
            Instances.Dispose();
        }

        if (entries is not null)
        {
            foreach (var entry in entries)
            {
                entry.MarkEvicted();
                entry.Release();
            }

            NativeMemoryTuning.TryTrim(force: true);
        }

        _shutdown.Dispose();
    }

    private long ReclaimMemory(long neededBytes, bool aggressive)
    {
        long freed = 0;
        List<AppCachedModule>? toEvict = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return freed;
            }

            var targetCount = aggressive ? 0 : Math.Max(1, _lru.Count / 2);
            while (_lru.Last is { } oldest && (_lru.Count > targetCount || (neededBytes > 0 && freed < neededBytes)))
            {
                _lru.RemoveLast();
                _cache.Remove(oldest.Value.CacheKey);
                _totalBytes -= oldest.Value.ModuleBytes;
                toEvict ??= [];
                toEvict.Add(oldest.Value);
                freed += oldest.Value.CacheChargeBytes;
                if (!aggressive && neededBytes > 0 && freed >= neededBytes)
                {
                    break;
                }
            }
        }

        if (toEvict is not null)
        {
            for (var i = 0; i < toEvict.Count; i++)
            {
                toEvict[i].MarkEvicted();
                toEvict[i].Release();
            }
        }

        return freed;
    }

    private async Task RunFlightAsync(
        AppModuleCacheKey cacheKey,
        string sha256,
        AppModuleSource source,
        LoadFlight flight,
        CancellationToken token)
    {
        AppCachedModuleResult outcome = HostingError.Failed();

        try
        {
            await _compileGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var bytesResult = await ReadAndVerifyAsync(source.Key, sha256, token).ConfigureAwait(false);
                outcome = bytesResult switch
                {
                    byte[] verified => await CompileAndPublishAsync(cacheKey, verified, source, flight, token).ConfigureAwait(false),
                    HostingError error => error,
                };
            }
            finally
            {
                _compileGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome = HostingError.Busy();
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed))
        {
            outcome = HostingError.Busy();
        }
        catch (Exception)
        {
            outcome = HostingError.Failed();
        }
        finally
        {
            if (!flight.Task.IsCompleted)
            {
                lock (_gate)
                {
                    if (_loading.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, flight))
                    {
                        _loading.Remove(cacheKey);
                    }
                }

                flight.Complete(outcome);
            }
        }
    }

    private async ValueTask<AppCachedModuleResult> CompileAndPublishAsync(
        AppModuleCacheKey cacheKey,
        byte[] moduleBytes,
        AppModuleSource source,
        LoadFlight flight,
        CancellationToken token)
    {
        var scratchBytes = _memoryBudget.EstimateCompileScratchBytes(moduleBytes.Length);
        using var compileLease = await _memoryBudget.AcquireCompileAsync(scratchBytes, DefaultCompileMemoryWait, token).ConfigureAwait(false);
        if (compileLease is null)
        {
            return HostingError.Busy();
        }

        var compiled = _compile(moduleBytes, source);
        return compiled switch
        {
            IAppModule module => PublishAndFinishFlight(cacheKey, module, moduleBytes.Length, source, flight),
            HostingError error => error,
        };
    }

    private bool ReserveModule(AppKey key, long bytes)
    {
        if (bytes > _memoryBudget.MaxAppCacheBytes)
        {
            return false;
        }

        while (!_memoryBudget.TryReserve(key, bytes))
        {
            var appFull = _memoryBudget.GetAppUsageBytes(key) + bytes > _memoryBudget.MaxAppCacheBytes;
            if (!appFull && _memoryBudget.GetProjectUsageBytes(key.ProjectId) + bytes <= _memoryBudget.MaxProjectCacheBytes)
            {
                return false;
            }

            AppCachedModule victim;
            lock (_gate)
            {
                var node = _lru.Last;
                while (node is not null)
                {
                    var app = node.Value.CacheKey.App;
                    if (appFull ? app == key : app.ProjectId == key.ProjectId)
                    {
                        break;
                    }

                    node = node.Previous;
                }

                if (node is null)
                {
                    return false;
                }

                victim = node.Value;
                _lru.Remove(node);
                _cache.Remove(victim.CacheKey);
                _totalBytes -= victim.ModuleBytes;
            }

            victim.MarkEvicted();
            victim.Release();
        }

        return true;
    }

    private AppCachedModuleResult PublishAndFinishFlight(
        AppModuleCacheKey cacheKey,
        IAppModule module,
        int moduleBytes,
        AppModuleSource source,
        LoadFlight flight)
    {
        var cacheChargeBytes = AppMemoryBudget.EstimateCompiledModuleBytes(moduleBytes);
        var reservedCharge = ReserveModule(cacheKey.App, cacheChargeBytes);
        if (!reservedCharge)
        {
            lock (_gate)
            {
                if (_loading.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, flight))
                {
                    _loading.Remove(cacheKey);
                }
            }

            try
            {
                module.Dispose();
            }
            catch (Exception)
            {
            }

            AppCachedModuleResult busy = HostingError.Busy();
            flight.Complete(busy);
            return busy;
        }

        var entry = new AppCachedModule(
            cacheKey,
            module,
            moduleBytes,
            cacheChargeBytes,
            source,
            Instances,
            _memoryBudget);
        List<AppCachedModule>? evicted = null;
        var disposedImmediately = false;
        AppCachedModuleResult result;

        lock (_gate)
        {
            if (_loading.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, flight))
            {
                _loading.Remove(cacheKey);
            }

            if (_disposed)
            {
                disposedImmediately = true;
                result = HostingError.Busy();
            }
            else if (_cache.TryGetValue(cacheKey, out var existing))
            {
                disposedImmediately = true;
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                result = existing.Value;
            }
            else
            {
                var node = _lru.AddFirst(entry);
                _cache.Add(cacheKey, node);
                _totalBytes += moduleBytes;

                while ((_cache.Count > _maxEntries || _totalBytes > _maxTotalBytes)
                    && _lru.Last is { } oldest
                    && !ReferenceEquals(oldest, node))
                {
                    _lru.RemoveLast();
                    _cache.Remove(oldest.Value.CacheKey);
                    _totalBytes -= oldest.Value.ModuleBytes;
                    evicted ??= [];
                    evicted.Add(oldest.Value);
                }

                result = entry;
            }
        }

        if (disposedImmediately)
        {
            entry.MarkEvicted();
            entry.Release();
        }

        if (evicted is not null)
        {
            foreach (var old in evicted)
            {
                old.MarkEvicted();
                old.Release();
            }
        }

        flight.Complete(result);
        return result;
    }

    private async ValueTask<ModuleBytesResult> ReadAndVerifyAsync(AppKey key, string sha256, CancellationToken cancellationToken)
    {
        var opened = await _blobs.OpenAsync(key, sha256, 0, null, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            AppBlobContent ready => await ReadContentAsync(ready, sha256, cancellationToken).ConfigureAwait(false),
            HostingError error => error,
        };
    }

    private static async ValueTask<ModuleBytesResult> ReadContentAsync(
        AppBlobContent content,
        string sha256,
        CancellationToken cancellationToken)
    {
        await using (content.ConfigureAwait(false))
        {
            if (content.Bytes is <= 0 or > AppPlatformLimits.MaxModuleBytes)
            {
                return HostingError.Invalid("The application module size is invalid.");
            }

            var bytes = new byte[(int)content.Bytes];
            var read = await content.Content.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read != bytes.Length || await content.Content.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            {
                return HostingError.Invalid("The application module size is invalid.");
            }

            var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actual, sha256, StringComparison.Ordinal))
            {
                return HostingError.Invalid("The application module digest does not match.");
            }

            return bytes;
        }
    }

    private static bool TryNormalizeDigest(string sha256, out string normalized)
    {
        if (sha256 is not { Length: 64 })
        {
            normalized = "";
            return false;
        }

        Span<char> chars = stackalloc char[64];
        for (var i = 0; i < 64; i++)
        {
            var c = sha256[i];
            if (c is >= '0' and <= '9' or >= 'a' and <= 'f')
            {
                chars[i] = c;
            }
            else if (c is >= 'A' and <= 'F')
            {
                chars[i] = (char)(c + ('a' - 'A'));
            }
            else
            {
                normalized = "";
                return false;
            }
        }

        normalized = new string(chars);
        return true;
    }

    private readonly union ModuleBytesResult(byte[], HostingError);

    private sealed class LoadFlight
    {
        private readonly TaskCompletionSource<AppCachedModuleResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AppCachedModuleResult> Task => _completion.Task;

        public void Complete(AppCachedModuleResult result) => _completion.TrySetResult(result);
    }
}
