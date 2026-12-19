namespace TerraScale.TearHost;

public sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = now.ToUniversalTime();
    private bool _firing;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        bool fireNow;
        lock (_gate)
        {
            TryReschedule(timer, dueTime, period, out fireNow);
            _timers.Add(timer);
        }

        if (fireNow)
        {
            FireDue();
        }

        return timer;
    }

    public void SetUtcNow(DateTimeOffset value)
    {
        if (TrySetUtcNowClockOnly(value))
        {
            FireDue();
        }
    }

    public void Advance(TimeSpan delta)
    {
        AdvanceClockOnly(delta);
        FireDue();
    }

    internal bool TrySetUtcNowClockOnly(DateTimeOffset value)
    {
        lock (_gate)
        {
            if (value > _now)
            {
                _now = value.ToUniversalTime();
                return true;
            }

            return false;
        }
    }

    internal void AdvanceClockOnly(TimeSpan delta)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);
        lock (_gate)
        {
            _now += delta;
        }
    }

    internal bool TryReschedule(ManualTimer timer, TimeSpan dueTime, TimeSpan period, out bool fireNow)
    {
        fireNow = false;
        lock (_gate)
        {
            if (timer.DisposedFlag)
            {
                return false;
            }

            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(dueTime, TimeSpan.Zero);
            }

            if (period != Timeout.InfiniteTimeSpan)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(period, TimeSpan.Zero);
            }

            timer.Due = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;
            timer.Period = period;
            fireNow = dueTime == TimeSpan.Zero;
            return true;
        }
    }

    internal void RemoveTimer(ManualTimer timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
        }
    }

    internal void FireDue()
    {
        lock (_gate)
        {
            if (_firing)
            {
                return;
            }

            _firing = true;
        }

        try
        {
            while (true)
            {
                ManualTimer? next = null;
                lock (_gate)
                {
                    foreach (var timer in _timers)
                    {
                        if (timer.Due is { } due && due <= _now && (next is null || due < next.Due))
                        {
                            next = timer;
                        }
                    }

                    if (next?.Due is not { } scheduled)
                    {
                        _firing = false;
                        return;
                    }

                    var period = next.Period.Ticks;
                    next.Due = period > 0 ? _now.AddTicks(period - (_now - scheduled).Ticks % period) : null;
                }

                next.Invoke();
            }
        }
        catch
        {
            lock (_gate)
            {
                _firing = false;
            }

            throw;
        }
    }

    internal sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; set; }

        public TimeSpan Period { get; set; } = Timeout.InfiniteTimeSpan;

        public bool DisposedFlag { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (owner.TryReschedule(this, dueTime, period, out var fireNow))
            {
                if (fireNow)
                {
                    owner.FireDue();
                }

                return true;
            }

            return false;
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (DisposedFlag)
                {
                    return;
                }

                DisposedFlag = true;
                Due = null;
                owner.RemoveTimer(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        internal void Invoke()
        {
            lock (owner._gate)
            {
                if (DisposedFlag)
                {
                    return;
                }
            }

            callback(state);
        }
    }
}

public sealed class TrialClock
{
    private static readonly long EpochTicks = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcDateTime.Ticks;

    private readonly Lock _gate = new();
    private TimeSpan _offset;

    public TrialClock(ulong nowNs)
    {
        Provider = new ManualTimeProvider(FromNs(nowNs));
    }

    public ManualTimeProvider Provider { get; }

    public DateTimeOffset Now => Provider.GetUtcNow();

    public void Sync(ulong nowNs)
    {
        bool updated;
        lock (_gate)
        {
            var target = FromNs(nowNs) + _offset;
            updated = Provider.TrySetUtcNowClockOnly(target);
        }

        if (updated)
        {
            Provider.FireDue();
        }
    }

    public void Advance(long milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        var delta = TimeSpan.FromMilliseconds(milliseconds);
        lock (_gate)
        {
            Provider.AdvanceClockOnly(delta);
            _offset += delta;
        }

        Provider.FireDue();
    }

    public static DateTimeOffset FromNs(ulong nowNs) =>
        new(checked(EpochTicks + (long)(nowNs / 100)), TimeSpan.Zero);
}
