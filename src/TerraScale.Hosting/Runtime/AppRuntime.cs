namespace TerraScale.Hosting;

public sealed class AppRuntime(WasmRuntime runtime, AppBundles bundles, PullAppRelease? pullRelease = null) : IDisposable
{
    private const int MaxInvocations = 8;
    private const int MaxLoads = 2;
    private const int CacheCapacity = 16;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<string, TaskCompletionSource<HostingError?>> _loading = new(StringComparer.Ordinal);
    private int _active;
    private TaskCompletionSource? _drained;

    public async ValueTask<AppReplyResult> InvokeAsync(
        AppKey key, string version, AppRequest request, byte[]? candidate, CancellationToken ct, string? writerNode = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryEnter())
        {
            return HostingError.Busy();
        }

        try
        {
            var loaded = await AcquireAsync(key, version, candidate, writerNode, ct).ConfigureAwait(false);
            return loaded switch
            {
                Entry ready => Invoke(ready, request, ct),
                HostingError error => error,
            };
        }
        finally
        {
            Exit();
        }
    }

    private bool TryEnter()
    {
        lock (_gate)
        {
            if (_drained is not null || _active >= MaxInvocations)
            {
                return false;
            }

            _active++;
            return true;
        }
    }

    private void Exit()
    {
        lock (_gate)
        {
            if (--_active == 0)
            {
                _drained?.TrySetResult();
            }
        }
    }

    private async ValueTask<LoadResult> AcquireAsync(AppKey key, string version, byte[]? candidate, string? writerNode, CancellationToken ct)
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
            var loaded = await LoadAsync(key, version, candidate, writerNode, ct).ConfigureAwait(false);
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

    private async ValueTask<LoadResult> LoadAsync(AppKey key, string version, byte[]? candidate, string? writerNode, CancellationToken ct)
    {
        if (candidate is { Length: 0 or > HostingLimits.MaxComponentBytes })
        {
            return HostingError.Invalid("The component size is invalid.");
        }

        AppBytesResult source = candidate is null
            ? await GetBundleAsync(key, version, writerNode, ct).ConfigureAwait(false)
            : candidate.AsSpan().ToArray();
        ct.ThrowIfCancellationRequested();
        WasmCompileResult compiled = source switch
        {
            byte[] bytes when AppBundles.Digest(bytes) == version => runtime.Compile(bytes),
            byte[] => HostingError.Invalid("The component does not match the release version."),
            HostingError error => error,
        };
        return compiled switch
        {
            CompiledApp app => Publish(version, app),
            HostingError error => error,
        };
    }

    private async ValueTask<AppBytesResult> GetBundleAsync(AppKey key, string version, string? writerNode, CancellationToken ct)
    {
        var found = await bundles.GetAsync(key, version, ct).ConfigureAwait(false);
        if (found is HostingError { Status: 404 } && pullRelease is not null
            && await pullRelease(key, version, writerNode, ct).ConfigureAwait(false))
        {
            return await bundles.GetAsync(key, version, ct).ConfigureAwait(false);
        }
        return found;
    }

    private Entry Publish(string version, CompiledApp app)
    {
        Entry? evicted = null;
        var entry = new Entry(version, app);
        lock (_gate)
        {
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
        Task drained;
        lock (_gate)
        {
            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = _active == 0 ? Task.CompletedTask : _drained.Task;
        }

        drained.GetAwaiter().GetResult();
        lock (_gate)
        {
            foreach (var entry in _lru)
            {
                entry.Release();
            }

            _cache.Clear();
            _lru.Clear();
        }
    }

    private readonly union LoadResult(Entry, HostingError);

    private sealed class Entry(string version, CompiledApp app)
    {
        private int _references = 1;
        public string Version { get; } = version;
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
