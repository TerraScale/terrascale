using System.Diagnostics.CodeAnalysis;

namespace TerraScale.Engine.Storage;

public sealed class KeyedGatePool : IDisposable
{
    private const int MaxPooledSemaphores = 256;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, GateEntry> _entries;
    private readonly Stack<GateEntry> _spare = new();
    private bool _disposed;

    public KeyedGatePool(StringComparer? comparer = null)
    {
        _entries = new Dictionary<string, GateEntry>(comparer ?? StringComparer.Ordinal);
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    public int PooledCount
    {
        get
        {
            lock (_lock)
            {
                return _spare.Count;
            }
        }
    }

    public ValueTask<GateLease> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<GateLease>(cancellationToken);
        }

        var entry = Reserve(key);
        if (entry.Semaphore.Wait(0, CancellationToken.None))
        {
            return ValueTask.FromResult(new GateLease(this, key, entry));
        }

        return AcquireSlowAsync(key, entry, cancellationToken);
    }

    private async ValueTask<GateLease> AcquireSlowAsync(string key, GateEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Return(key, entry, releaseSemaphore: false);
            throw;
        }

        return new GateLease(this, key, entry);
    }

    public bool TryAcquire(string key, [NotNullWhen(true)] out GateLease? lease)
    {
        ArgumentNullException.ThrowIfNull(key);
        var entry = Reserve(key);
        if (entry.Semaphore.Wait(0))
        {
            lease = new GateLease(this, key, entry);
            return true;
        }

        Return(key, entry, releaseSemaphore: false);
        lease = null;
        return false;
    }

    internal bool TryAcquireFast(string key, out FastGateLease lease)
    {
        ArgumentNullException.ThrowIfNull(key);
        var entry = Reserve(key);
        if (entry.Semaphore.Wait(0))
        {
            lease = new FastGateLease(this, key, entry);
            return true;
        }

        Return(key, entry, releaseSemaphore: false);
        lease = default;
        return false;
    }

    internal GateEntry PinEntry(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Reserve(key);
    }

    internal void UnpinEntry(string key, GateEntry entry) =>
        Return(key, entry, releaseSemaphore: false);

    internal bool TryEnterPinned(GateEntry entry) =>
        !Volatile.Read(ref _disposed) && entry.Semaphore.Wait(0);

    internal static void ExitPinned(GateEntry entry) =>
        entry.Semaphore.Release();

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            while (_spare.TryPop(out var spare))
            {
                spare.Semaphore.Dispose();
            }
        }
    }

    private GateEntry Reserve(string key)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = _spare.TryPop(out var pooled) ? pooled : new GateEntry(new SemaphoreSlim(1, 1));
                _entries[key] = entry;
            }

            entry.References++;
            return entry;
        }
    }

    internal void Return(string key, GateEntry entry, bool releaseSemaphore)
    {
        SemaphoreSlim? retired = null;
        lock (_lock)
        {
            if (releaseSemaphore)
            {
                entry.Semaphore.Release();
            }

            entry.References--;
            if (entry.References > 0)
            {
                return;
            }

            _entries.Remove(key);
            if (!_disposed && _spare.Count < MaxPooledSemaphores && entry.Semaphore.CurrentCount == 1)
            {
                _spare.Push(entry);
            }
            else
            {
                retired = entry.Semaphore;
            }
        }

        retired?.Dispose();
    }

    internal sealed class GateEntry(SemaphoreSlim semaphore)
    {
        public SemaphoreSlim Semaphore { get; } = semaphore;

        public int References { get; set; }
    }

    internal struct FastGateLease : IDisposable
    {
        private KeyedGatePool? _pool;
        private string? _key;
        private GateEntry? _entry;

        internal FastGateLease(KeyedGatePool pool, string key, GateEntry entry)
        {
            _pool = pool;
            _key = key;
            _entry = entry;
        }

        public void Dispose()
        {
            try
            {
                if (_pool is not null && _entry is not null && _key is not null)
                {
                    _pool.Return(_key, _entry, releaseSemaphore: true);
                }
            }
            finally
            {
                _pool = null;
                _key = null;
                _entry = null;
            }
        }
    }
}

public sealed class GateLease : IDisposable, IAsyncDisposable
{
    private readonly string _key;
    private KeyedGatePool? _pool;
    private KeyedGatePool.GateEntry? _entry;

    internal GateLease(KeyedGatePool pool, string key, KeyedGatePool.GateEntry entry)
    {
        _pool = pool;
        _key = key;
        _entry = entry;
    }

    public void Dispose()
    {
        var pool = Interlocked.Exchange(ref _pool, null);
        var entry = Interlocked.Exchange(ref _entry, null);
        if (pool is not null && entry is not null)
        {
            pool.Return(_key, entry, releaseSemaphore: true);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
