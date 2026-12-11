namespace TerraScale.TearHost;

public sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = now;
    private long _timestamp;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            _timestamp += TimeSpan.TicksPerMillisecond;
            return _timestamp;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        FireDue();
        return timer;
    }

    public void SetUtcNow(DateTimeOffset value)
    {
        lock (_gate)
        {
            if (value > _now)
            {
                _now = value;
            }
        }

        FireDue();
    }

    public void Advance(TimeSpan delta)
    {
        DateTimeOffset next;
        lock (_gate)
        {
            next = _now + delta;
            if (next > _now)
            {
                _now = next;
            }
        }

        FireDue();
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

            timer.Period = period;
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                timer.Due = null;
                return true;
            }

            var due = dueTime <= TimeSpan.Zero ? _now : _now + dueTime;
            timer.Due = due;
            fireNow = due <= _now;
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

    private void FireDue()
    {
        while (true)
        {
            List<ManualTimer>? dueTimers = null;
            lock (_gate)
            {
                for (var i = 0; i < _timers.Count; i++)
                {
                    var timer = _timers[i];
                    if (timer.DisposedFlag || timer.Due is not { } due || due > _now)
                    {
                        continue;
                    }

                    if (timer.Period == Timeout.InfiniteTimeSpan)
                    {
                        timer.Due = null;
                    }
                    else
                    {
                        var next = due + timer.Period;
                        var guard = 0;
                        while (next <= _now && guard < 10000)
                        {
                            next += timer.Period;
                            guard++;
                        }

                        timer.Due = next;
                    }

                    (dueTimers ??= []).Add(timer);
                }
            }

            if (dueTimers is null || dueTimers.Count == 0)
            {
                return;
            }

            for (var i = 0; i < dueTimers.Count; i++)
            {
                dueTimers[i].Invoke();
            }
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
            if (DisposedFlag)
            {
                return;
            }

            DisposedFlag = true;
            Due = null;
            owner.RemoveTimer(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        internal void Invoke()
        {
            if (!DisposedFlag)
            {
                callback(state);
            }
        }
    }
}

public sealed class TrialClock
{
    private static readonly long EpochTicks = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcDateTime.Ticks;

    private TimeSpan _offset;

    public TrialClock(ulong nowNs)
    {
        Provider = new ManualTimeProvider(FromNs(nowNs));
    }

    public ManualTimeProvider Provider { get; }

    public DateTimeOffset Now => Provider.GetUtcNow();

    public void Sync(ulong nowNs)
    {
        var target = FromNs(nowNs) + _offset;
        if (target > Provider.GetUtcNow())
        {
            Provider.SetUtcNow(target);
        }
    }

    public void Advance(long milliseconds)
    {
        var delta = TimeSpan.FromMilliseconds(milliseconds);
        _offset += delta;
        Provider.Advance(delta);
    }

    public static DateTimeOffset FromNs(ulong nowNs) =>
        new(checked(EpochTicks + (long)(nowNs / 100)), TimeSpan.Zero);
}
