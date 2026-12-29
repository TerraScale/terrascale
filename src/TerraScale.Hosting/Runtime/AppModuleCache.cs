using System.Security.Cryptography;

namespace TerraScale.Hosting;

public delegate AppModuleResult AppModuleCompile(byte[] module, AppModuleSource source);

internal readonly union AppCachedModuleResult(AppCachedModule, HostingError);

internal readonly record struct AppModuleCacheKey(
    AppKey App,
    string ModuleSha256,
    AppManifestLimits Limits,
    AppInstances Instances);

internal sealed class AppCachedModule
{
    private int _references = 1;
    private int _evicted;
    private int _interrupted;

    public AppCachedModule(
        AppModuleCacheKey cacheKey,
        IAppModule module,
        int moduleBytes,
        AppInstances instances,
        int concurrency)
    {
        CacheKey = cacheKey;
        Module = module;
        ModuleBytes = moduleBytes;
        Pool = new AppInstancePool(module, instances, concurrency, TryAcquireForRefill, Release);
    }

    public AppModuleCacheKey CacheKey { get; }

    public IAppModule Module { get; }

    public AppInstancePool Pool { get; }

    public int ModuleBytes { get; }

    public bool IsInterrupted => Volatile.Read(ref _interrupted) != 0;

    public bool TryAcquireForCall()
    {
        while (true)
        {
            if (Volatile.Read(ref _interrupted) != 0)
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

    public bool TryAcquireForRefill()
    {
        while (true)
        {
            if (Volatile.Read(ref _interrupted) != 0 || Volatile.Read(ref _evicted) != 0)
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
        Pool.DrainIdle();
    }

    public void MarkInterrupted()
    {
        Interlocked.Exchange(ref _interrupted, 1);
        Interlocked.Exchange(ref _evicted, 1);
        Pool.DrainIdle();
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0)
        {
            return;
        }

        try
        {
            Pool.Dispose();
        }
        finally
        {
            Module.Dispose();
        }
    }
}

public sealed class AppModuleCache : IAsyncDisposable, IDisposable
{
    public const int DefaultMaxEntries = 64;
    public const long DefaultMaxTotalBytes = 512L * 1024 * 1024;

    private readonly IAppBlobs _blobs;
    private readonly AppModuleCompile _compile;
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

    public AppModuleCache(
        IAppBlobs blobs,
        AppModuleCompile compile,
        int maxEntries = DefaultMaxEntries,
        long maxTotalBytes = DefaultMaxTotalBytes,
        int maxParallelCompiles = 0)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(compile);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes);

        _blobs = blobs;
        _compile = compile;
        _maxEntries = maxEntries;
        _maxTotalBytes = maxTotalBytes;
        var parallelCompiles = maxParallelCompiles > 0
            ? maxParallelCompiles
            : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        _compileGate = new SemaphoreSlim(parallelCompiles, parallelCompiles);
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
            await Task.Run(entry.Pool.Warm, cancellationToken).ConfigureAwait(false);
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

        var cacheKey = new AppModuleCacheKey(source.Key, sha256, source.Manifest.Limits, source.Manifest.Instances);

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

    internal void Retire(AppCachedModule entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entry.MarkInterrupted();

        var removed = false;
        lock (_gate)
        {
            if (_cache.TryGetValue(entry.CacheKey, out var node) && ReferenceEquals(node.Value, entry))
            {
                _cache.Remove(entry.CacheKey);
                _lru.Remove(node);
                _totalBytes -= entry.ModuleBytes;
                removed = true;
            }
        }

        if (removed)
        {
            entry.Release();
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

        _shutdown.Cancel();

        if (entries is not null)
        {
            foreach (var entry in entries)
            {
                entry.MarkEvicted();
                entry.Release();
            }
        }

        _shutdown.Dispose();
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
            var bytesResult = await ReadAndVerifyAsync(source.Key, sha256, token).ConfigureAwait(false);
            outcome = bytesResult switch
            {
                byte[] verified => await CompileAndPublishAsync(cacheKey, verified, source, flight, token).ConfigureAwait(false),
                HostingError error => error,
            };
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
        await _compileGate.WaitAsync(token).ConfigureAwait(false);
        AppModuleResult compiled;
        try
        {
            compiled = _compile(moduleBytes, source);
        }
        finally
        {
            _compileGate.Release();
        }

        return compiled switch
        {
            IAppModule module => PublishAndFinishFlight(cacheKey, module, moduleBytes.Length, source.Manifest, flight),
            HostingError error => error,
        };
    }

    private AppCachedModuleResult PublishAndFinishFlight(
        AppModuleCacheKey cacheKey,
        IAppModule module,
        int moduleBytes,
        AppManifest manifest,
        LoadFlight flight)
    {
        var entry = new AppCachedModule(cacheKey, module, moduleBytes, manifest.Instances, manifest.Limits.Concurrency);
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
            else if (_cache.TryGetValue(cacheKey, out var existing) && !existing.Value.IsInterrupted)
            {
                disposedImmediately = true;
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                result = existing.Value;
            }
            else
            {
                if (_cache.TryGetValue(cacheKey, out var stale))
                {
                    _cache.Remove(cacheKey);
                    _lru.Remove(stale);
                    _totalBytes -= stale.Value.ModuleBytes;
                    evicted ??= [];
                    evicted.Add(stale.Value);
                }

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
        else if (manifest.Instances == AppInstances.Fresh)
        {
            entry.Pool.TriggerRefill();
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

            var initialCapacity = (int)Math.Min(content.Bytes, 1024 * 1024);
            using var buffer = new MemoryStream(initialCapacity);
            var chunk = new byte[Math.Min(65536, initialCapacity)];
            long total = 0;

            while (true)
            {
                var read = await content.Content.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > AppPlatformLimits.MaxModuleBytes)
                {
                    return HostingError.Invalid("The application module size is invalid.");
                }

                buffer.Write(chunk, 0, read);
            }

            if (total == 0)
            {
                return HostingError.Invalid("The application module size is invalid.");
            }

            var bytes = buffer.ToArray();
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
