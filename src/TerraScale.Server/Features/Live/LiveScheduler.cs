namespace TerraScale.Server.Features.Live;

public sealed class LiveScheduler
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly double _chargeMs;
    private readonly Dictionary<string, Tenant> _tenants = new(StringComparer.Ordinal);
    private readonly HashSet<Tenant> _waiting = new(ReferenceEqualityComparer.Instance);
    private double _floor;
    private int _free;

    public LiveScheduler(int slots, TimeSpan charge, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slots, 1);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _free = slots;
        _chargeMs = charge.TotalMilliseconds;
        _timeProvider = timeProvider;
    }

    public ValueTask<LiveSlot> AcquireAsync(string tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<LiveSlot>(cancellationToken);
        }

        TaskCompletionSource<LiveSlot> waiter;
        lock (_lock)
        {
            if (!_tenants.TryGetValue(tenantId, out var tenant))
            {
                tenant = new Tenant(tenantId);
                _tenants[tenantId] = tenant;
            }

            if (tenant.Waiters.Count == 0 && tenant.Held == 0)
            {
                tenant.Used = Math.Max(tenant.Used, _floor);
            }

            if (_free > 0 && _waiting.Count == 0)
            {
                _free--;
                tenant.Held++;
                _floor = Math.Max(_floor, tenant.Used);
                tenant.Used += _chargeMs;
                return ValueTask.FromResult(new LiveSlot(this, tenant, _timeProvider.GetTimestamp()));
            }

            waiter = new TaskCompletionSource<LiveSlot>(TaskCreationOptions.RunContinuationsAsynchronously);
            tenant.Waiters.Enqueue(waiter);
            _waiting.Add(tenant);
            DispatchLocked();
        }

        return WaitForSlotAsync(waiter, cancellationToken);
    }

    private static async ValueTask<LiveSlot> WaitForSlotAsync(TaskCompletionSource<LiveSlot> waiter, CancellationToken cancellationToken)
    {
        await using var registration = cancellationToken.Register(static state => ((TaskCompletionSource<LiveSlot>)state!).TrySetCanceled(), waiter);
        return await waiter.Task;
    }

    internal void Release(Tenant tenant, long started)
    {
        var held = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        lock (_lock)
        {
            _free++;
            tenant.Held--;
            tenant.Used += held - _chargeMs;
            DispatchLocked();
            if (tenant.Held == 0 && tenant.Waiters.Count == 0 && tenant.Used <= _floor)
            {
                _tenants.Remove(tenant.Id);
            }
        }
    }

    private void DispatchLocked()
    {
        while (_free > 0 && Next() is { } tenant)
        {
            while (tenant.Waiters.TryDequeue(out var waiter))
            {
                if (waiter.TrySetResult(new LiveSlot(this, tenant, _timeProvider.GetTimestamp())))
                {
                    _free--;
                    tenant.Held++;
                    _floor = Math.Max(_floor, tenant.Used);
                    tenant.Used += _chargeMs;
                    break;
                }
            }

            if (tenant.Waiters.Count == 0)
            {
                _waiting.Remove(tenant);
            }
        }
    }

    private Tenant? Next()
    {
        Tenant? best = null;
        foreach (var tenant in _waiting)
        {
            if (best is null || tenant.Used < best.Used || (tenant.Used == best.Used && tenant.Held < best.Held))
            {
                best = tenant;
            }
        }

        return best;
    }

    internal sealed class Tenant(string id)
    {
        public string Id { get; } = id;

        public Queue<TaskCompletionSource<LiveSlot>> Waiters { get; } = new();

        public double Used { get; set; }

        public int Held { get; set; }
    }
}

public sealed class LiveSlot : IDisposable
{
    private readonly LiveScheduler.Tenant _tenant;
    private readonly long _started;
    private LiveScheduler? _scheduler;

    internal LiveSlot(LiveScheduler scheduler, LiveScheduler.Tenant tenant, long started)
    {
        _scheduler = scheduler;
        _tenant = tenant;
        _started = started;
    }

    public void Dispose() => Interlocked.Exchange(ref _scheduler, null)?.Release(_tenant, _started);
}
