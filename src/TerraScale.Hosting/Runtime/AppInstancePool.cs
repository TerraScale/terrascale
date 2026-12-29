namespace TerraScale.Hosting;

public sealed class AppInstanceLease
{
    private int _returned;

    internal AppInstanceLease(AppInstancePool.Slot slot)
    {
        Slot = slot;
    }

    internal AppInstancePool.Slot Slot { get; }

    public IAppInstance Instance => Slot.Instance;

    public int Calls => Slot.Calls;

    internal bool TryMarkReturned() => Interlocked.Exchange(ref _returned, 1) == 0;
}

public sealed class AppInstancePool : IDisposable
{
    private readonly IAppModule _module;
    private readonly AppInstances _mode;
    private readonly int _maxIdle;
    private readonly int _freshTarget;
    private readonly int _maxCallsPerInstance;
    private readonly Func<bool>? _tryAcquireOwner;
    private readonly Action? _releaseOwner;
    private readonly Lock _gate = new();
    private readonly Stack<Slot> _idle = new();
    private int _refilling;
    private int _draining;
    private int _disposed;

    public AppInstancePool(
        IAppModule module,
        AppInstances mode,
        int concurrency,
        int maxCallsPerInstance = AppPlatformLimits.MaxCallsPerInstance,
        int freshWarmCount = 0)
        : this(module, mode, concurrency, null, null, maxCallsPerInstance, freshWarmCount)
    {
    }

    internal AppInstancePool(
        IAppModule module,
        AppInstances mode,
        int concurrency,
        Func<bool>? tryAcquireOwner,
        Action? releaseOwner,
        int maxCallsPerInstance = AppPlatformLimits.MaxCallsPerInstance,
        int freshWarmCount = 0)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCallsPerInstance);

        _module = module;
        _mode = mode;
        var boundedConcurrency = Math.Max(1, concurrency);
        _maxIdle = boundedConcurrency;
        _freshTarget = freshWarmCount > 0 ? freshWarmCount : Math.Clamp(boundedConcurrency, 2, 4);
        _maxCallsPerInstance = maxCallsPerInstance;
        _tryAcquireOwner = tryAcquireOwner;
        _releaseOwner = releaseOwner;
    }

    public int IdleCount
    {
        get
        {
            lock (_gate)
            {
                return _idle.Count;
            }
        }
    }

    public AppInstanceLease Rent()
    {
        Slot? slot = null;
        var needRefill = false;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_idle.Count > 0)
            {
                slot = _idle.Pop();
            }

            if (_mode == AppInstances.Fresh && _draining == 0 && _idle.Count + _refilling < _freshTarget)
            {
                needRefill = true;
            }
        }

        if (needRefill)
        {
            TriggerRefill();
        }

        slot ??= new Slot(_module.CreateInstance());
        return new AppInstanceLease(slot);
    }

    public void Return(AppInstanceLease lease, bool healthy, bool countCall = true)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!lease.TryMarkReturned())
        {
            return;
        }

        var slot = lease.Slot;
        if (countCall)
        {
            slot.Calls++;
        }

        var keep = false;
        var needRefill = false;

        if (_mode == AppInstances.Fresh)
        {
            if (!countCall && healthy)
            {
                lock (_gate)
                {
                    if (_draining == 0 && _disposed == 0 && _idle.Count < _freshTarget)
                    {
                        _idle.Push(slot);
                        keep = true;
                    }
                }
            }

            needRefill = Volatile.Read(ref _draining) == 0 && Volatile.Read(ref _disposed) == 0;
        }
        else if (healthy && slot.Calls < _maxCallsPerInstance)
        {
            lock (_gate)
            {
                if (_draining == 0 && _disposed == 0 && _idle.Count < _maxIdle)
                {
                    _idle.Push(slot);
                    keep = true;
                }
            }
        }

        if (!keep)
        {
            slot.Instance.Dispose();
        }

        if (needRefill)
        {
            TriggerRefill();
        }
    }

    public void Warm()
    {
        var target = _mode == AppInstances.Fresh ? _freshTarget : 1;
        while (true)
        {
            lock (_gate)
            {
                if (_draining != 0 || _disposed != 0 || _idle.Count >= target)
                {
                    return;
                }
            }

            var created = _module.CreateInstance();
            var kept = false;
            lock (_gate)
            {
                if (_draining == 0 && _disposed == 0 && _idle.Count < target)
                {
                    _idle.Push(new Slot(created));
                    kept = true;
                }
            }

            if (!kept)
            {
                created.Dispose();
                return;
            }
        }
    }

    public void TriggerRefill()
    {
        if (_mode != AppInstances.Fresh)
        {
            return;
        }

        var toSchedule = 0;
        lock (_gate)
        {
            if (_draining != 0 || _disposed != 0)
            {
                return;
            }

            var deficit = _freshTarget - (_idle.Count + _refilling);
            if (deficit <= 0)
            {
                return;
            }

            toSchedule = deficit;
            _refilling += deficit;
        }

        for (var i = 0; i < toSchedule; i++)
        {
            if (_tryAcquireOwner is not null && !_tryAcquireOwner())
            {
                var remaining = toSchedule - i;
                lock (_gate)
                {
                    _refilling -= remaining;
                }

                return;
            }

            ThreadPool.UnsafeQueueUserWorkItem(static state => ((AppInstancePool)state).RefillOne(), this, preferLocal: false);
        }
    }

    public void DrainIdle()
    {
        List<Slot>? toDispose = null;
        lock (_gate)
        {
            _draining = 1;
            if (_idle.Count > 0)
            {
                toDispose = new List<Slot>(_idle.Count);
                while (_idle.Count > 0)
                {
                    toDispose.Add(_idle.Pop());
                }
            }
        }

        DisposeSlots(toDispose);
    }

    public void Dispose()
    {
        List<Slot>? toDispose = null;
        lock (_gate)
        {
            _draining = 1;
            _disposed = 1;
            if (_idle.Count > 0)
            {
                toDispose = new List<Slot>(_idle.Count);
                while (_idle.Count > 0)
                {
                    toDispose.Add(_idle.Pop());
                }
            }
        }

        DisposeSlots(toDispose);
    }

    private void RefillOne()
    {
        IAppInstance? created = null;
        try
        {
            if (Volatile.Read(ref _draining) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            created = _module.CreateInstance();
            var kept = false;
            lock (_gate)
            {
                if (_draining == 0 && _disposed == 0 && _idle.Count < _freshTarget)
                {
                    _idle.Push(new Slot(created));
                    kept = true;
                }
            }

            if (kept)
            {
                created = null;
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            created?.Dispose();
            lock (_gate)
            {
                _refilling--;
            }

            _releaseOwner?.Invoke();
        }
    }

    private static void DisposeSlots(List<Slot>? slots)
    {
        if (slots is null)
        {
            return;
        }

        foreach (var slot in slots)
        {
            try
            {
                slot.Instance.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    internal sealed class Slot(IAppInstance instance)
    {
        public IAppInstance Instance { get; } = instance;
        public int Calls { get; set; }
    }
}
