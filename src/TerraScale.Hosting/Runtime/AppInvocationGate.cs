namespace TerraScale.Hosting;

internal sealed class AppInvocationGate
{
    private readonly int _capacity;
    private readonly int _maxActivePerApp;
    private readonly int _maxQueued;
    private readonly int _maxQueuedPerApp;
    private readonly TimeSpan _maxWait;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<AppKey, int> _activePerApp = [];
    private readonly Dictionary<AppKey, Lane> _lanes = [];
    private readonly LinkedList<Lane> _ring = new();
    private int _active;
    private int _queued;
    private bool _closed;
    private TaskCompletionSource? _drained;

    public AppInvocationGate(
        int capacity,
        int maxQueued,
        int maxQueuedPerApp,
        TimeSpan maxWait,
        TimeProvider time,
        int maxActivePerApp = 0)
    {
        _capacity = Math.Max(1, capacity);
        _maxActivePerApp = maxActivePerApp > 0
            ? Math.Clamp(maxActivePerApp, 1, _capacity)
            : ComputeDefaultMaxActivePerApp(_capacity);
        _maxQueued = maxQueued;
        _maxQueuedPerApp = maxQueuedPerApp;
        _maxWait = maxWait;
        _time = time;
    }

    public int MaxActivePerApp => _maxActivePerApp;

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    public int QueuedCount
    {
        get
        {
            lock (_gate)
            {
                return _queued;
            }
        }
    }

    public static int ComputeDefaultMaxActivePerApp(int capacity) =>
        Math.Max(1, capacity / 2);

    public ValueTask<bool> EnterAsync(AppKey key, CancellationToken ct) =>
        EnterAsync(key, _maxWait, ct);

    public async ValueTask<bool> EnterAsync(AppKey key, TimeSpan maxWait, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_gate)
        {
            if (_closed)
            {
                return false;
            }

            var appActive = _activePerApp.GetValueOrDefault(key);
            if (_active < _capacity && appActive < _maxActivePerApp && !HasEligibleWaiterLocked())
            {
                _active++;
                _activePerApp[key] = appActive + 1;
                return true;
            }

            if (maxWait <= TimeSpan.Zero || _queued >= _maxQueued)
            {
                return false;
            }

            if (!_lanes.TryGetValue(key, out var lane))
            {
                lane = new Lane(key);
                _lanes.Add(key, lane);
            }
            else if (lane.Waiters.Count >= _maxQueuedPerApp)
            {
                return false;
            }

            if (lane.Ring is null)
            {
                lane.Ring = _ring.AddLast(lane);
            }

            waiter = new Waiter(this, lane);
            waiter.Node = lane.Waiters.AddLast(waiter);
            _queued++;
        }

        var wait = maxWait < _maxWait ? maxWait : _maxWait;
        using var timer = _time.CreateTimer(static state => ((Waiter)state!).Expire(), waiter, wait, Timeout.InfiniteTimeSpan);
        using var registration = ct.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), waiter);
        return await waiter.Task.ConfigureAwait(false);
    }

    public void Exit(AppKey key)
    {
        Waiter? next;
        lock (_gate)
        {
            if (_activePerApp.TryGetValue(key, out var current))
            {
                if (current <= 1)
                {
                    _activePerApp.Remove(key);
                }
                else
                {
                    _activePerApp[key] = current - 1;
                }
            }

            _active--;
            next = DequeueEligibleLocked();
            if (next is not null)
            {
                _active++;
                _activePerApp[next.Lane.Key] = _activePerApp.GetValueOrDefault(next.Lane.Key) + 1;
            }
            else if (_active == 0)
            {
                _drained?.TrySetResult();
            }
        }

        next?.Grant();
    }

    public Task CloseAsync()
    {
        List<Waiter> rejected = [];
        Task drained;
        lock (_gate)
        {
            _closed = true;
            while (_ring.First is { } first)
            {
                var waiter = first.Value.Waiters.First!.Value;
                Detach(waiter);
                rejected.Add(waiter);
            }

            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = _active == 0 ? Task.CompletedTask : _drained.Task;
        }

        foreach (var waiter in rejected)
        {
            waiter.Reject();
        }

        return drained;
    }

    private bool HasEligibleWaiterLocked()
    {
        if (_queued == 0)
        {
            return false;
        }

        for (var node = _ring.First; node is not null; node = node.Next)
        {
            if (_activePerApp.GetValueOrDefault(node.Value.Key) < _maxActivePerApp)
            {
                return true;
            }
        }

        return false;
    }

    private Waiter? DequeueEligibleLocked()
    {
        if (_ring.Count == 0 || _active >= _capacity)
        {
            return null;
        }

        Lane? bestLane = null;
        var bestActive = int.MaxValue;
        for (var node = _ring.First; node is not null; node = node.Next)
        {
            var lane = node.Value;
            var laneActive = _activePerApp.GetValueOrDefault(lane.Key);
            if (laneActive >= _maxActivePerApp)
            {
                continue;
            }

            if (laneActive < bestActive)
            {
                bestActive = laneActive;
                bestLane = lane;
                if (laneActive == 0)
                {
                    break;
                }
            }
        }

        if (bestLane is null)
        {
            return null;
        }

        var waiter = bestLane.Waiters.First!.Value;
        Detach(waiter);
        if (bestLane.Ring is not null)
        {
            _ring.Remove(bestLane.Ring);
            bestLane.Ring = _ring.AddLast(bestLane);
        }

        return waiter;
    }

    private bool TryRemove(Waiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Node is null)
            {
                return false;
            }

            Detach(waiter);
            return true;
        }
    }

    private void Detach(Waiter waiter)
    {
        var lane = waiter.Lane;
        lane.Waiters.Remove(waiter.Node!);
        waiter.Node = null;
        _queued--;
        if (lane.Waiters.Count == 0)
        {
            _ring.Remove(lane.Ring!);
            lane.Ring = null;
            _lanes.Remove(lane.Key);
        }
    }

    private sealed class Lane(AppKey key)
    {
        public AppKey Key { get; } = key;
        public LinkedList<Waiter> Waiters { get; } = new();
        public LinkedListNode<Lane>? Ring { get; set; }
    }

    private sealed class Waiter(AppInvocationGate owner, Lane lane)
    {
        private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Lane Lane { get; } = lane;
        public LinkedListNode<Waiter>? Node { get; set; }
        public Task<bool> Task => _completion.Task;

        public void Grant() => _completion.TrySetResult(true);

        public void Reject() => _completion.TrySetResult(false);

        public void Expire()
        {
            if (owner.TryRemove(this))
            {
                Reject();
            }
        }

        public void Cancel(CancellationToken token)
        {
            if (owner.TryRemove(this))
            {
                _completion.TrySetCanceled(token);
            }
        }
    }
}
