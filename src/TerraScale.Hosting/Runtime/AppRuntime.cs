namespace TerraScale.Hosting;

public sealed class AppRuntime(WasmRuntime runtime, AppBundles bundles, TimeProvider time) : IDisposable
{
    private const int MaxInvocations = 8;
    private const int MaxQueued = 1024;
    private const int MaxQueuedPerApp = 256;
    private const int MaxLoads = 2;
    private const int CacheCapacity = 16;

    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    private readonly AppInvocationGate _invocations = new(MaxInvocations, MaxQueued, MaxQueuedPerApp, MaxWait, time);
    private readonly Lock _gate = new();
    private readonly Dictionary<CacheKey, LinkedListNode<Entry>> _cache = [];
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<CacheKey, TaskCompletionSource<HostingError?>> _loading = [];
    private bool _disposed;

    public async ValueTask<AppReplyResult> InvokeAsync(
        AppKey key, string version, AppRequest request, byte[]? candidate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!await _invocations.EnterAsync(key, ct).ConfigureAwait(false))
        {
            return HostingError.Busy();
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var loaded = await AcquireAsync(new CacheKey(key, version), candidate, ct).ConfigureAwait(false);
            return loaded switch
            {
                Entry ready => Invoke(ready, request, ct),
                HostingError error => error,
            };
        }
        finally
        {
            _invocations.Exit();
        }
    }

    private async ValueTask<LoadResult> AcquireAsync(CacheKey version, byte[]? candidate, CancellationToken ct)
    {
        TaskCompletionSource<HostingError?> load;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task<HostingError?> pending;
            lock (_gate)
            {
                if (_cache.TryGetValue(version, out var node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    node.Value.Acquire();
                    return node.Value;
                }

                if (!_loading.TryGetValue(version, out var current))
                {
                    if (_loading.Count >= MaxLoads)
                    {
                        return HostingError.Busy();
                    }

                    load = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _loading.Add(version, load);
                    break;
                }

                pending = current.Task;
            }

            if (await pending.WaitAsync(ct).ConfigureAwait(false) is { } error)
            {
                return error;
            }
        }

        HostingError? failure = null;
        try
        {
            var loaded = await LoadAsync(version, candidate, ct).ConfigureAwait(false);
            failure = loaded switch
            {
                Entry => null,
                HostingError error => error,
            };
            return loaded;
        }
        finally
        {
            lock (_gate)
            {
                _loading.Remove(version);
                load.SetResult(failure);
            }
        }
    }

    private async ValueTask<LoadResult> LoadAsync(CacheKey version, byte[]? candidate, CancellationToken ct)
    {
        if (candidate is { Length: 0 or > HostingLimits.MaxComponentBytes })
        {
            return HostingError.Invalid("The component size is invalid.");
        }

        AppBytesResult source = candidate is null
            ? await bundles.GetAsync(version.App, version.Version, ct).ConfigureAwait(false)
            : candidate.AsSpan().ToArray();
        ct.ThrowIfCancellationRequested();
        WasmCompileResult compiled = source switch
        {
            byte[] bytes when AppBundles.Digest(bytes) == version.Version => runtime.Compile(bytes),
            byte[] => HostingError.Invalid("The component does not match the release version."),
            HostingError error => error,
        };
        return compiled switch
        {
            CompiledApp app => Publish(version, app),
            HostingError error => error,
        };
    }

    private Entry Publish(CacheKey version, CompiledApp app)
    {
        Entry? evicted = null;
        var entry = new Entry(version, app);
        lock (_gate)
        {
            if (_disposed)
            {
                return entry;
            }

            _cache.Add(version, _lru.AddFirst(entry));
            entry.Acquire();
            if (_cache.Count > CacheCapacity && _lru.Last is { } oldest)
            {
                evicted = oldest.Value;
                _lru.RemoveLast();
                _cache.Remove(evicted.Version);
            }
        }

        evicted?.Release();
        return entry;
    }

    private static AppReplyResult Invoke(Entry entry, AppRequest request, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return entry.App.Invoke(request);
        }
        finally
        {
            entry.Release();
        }
    }

    public void Dispose()
    {
        _invocations.CloseAsync().GetAwaiter().GetResult();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _lru)
            {
                entry.Release();
            }

            _cache.Clear();
            _lru.Clear();
        }
    }

    private readonly union LoadResult(Entry, HostingError);

    private readonly record struct CacheKey(AppKey App, string Version);

    private sealed class Entry(CacheKey version, CompiledApp app)
    {
        private int _references = 1;
        public CacheKey Version { get; } = version;
        public CompiledApp App { get; } = app;

        public void Acquire() => Interlocked.Increment(ref _references);

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0)
            {
                App.Dispose();
            }
        }
    }
}
