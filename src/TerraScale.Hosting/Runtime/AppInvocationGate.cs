namespace TerraScale.Hosting;

internal sealed class AppInvocationGate(int capacity, int maxQueued, int maxQueuedPerApp, TimeSpan maxWait, TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<AppKey, Lane> _lanes = [];
    private readonly LinkedList<Lane> _ring = new();
    private int _active;
    private int _queued;
    private bool _closed;
    private TaskCompletionSource? _drained;

    public async ValueTask<bool> EnterAsync(AppKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_gate)
        {
            if (_closed)
            {
                return false;
            }

            if (_active < capacity && _queued == 0)
            {
                _active++;
                return true;
            }

            if (_queued >= maxQueued)
            {
                return false;
            }

            if (!_lanes.TryGetValue(key, out var lane))
            {
                lane = new Lane(key);
                _lanes.Add(key, lane);
            }
            else if (lane.Waiters.Count >= maxQueuedPerApp)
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

        using var timer = time.CreateTimer(static state => ((Waiter)state!).Expire(), waiter, maxWait, Timeout.InfiniteTimeSpan);
        using var registration = ct.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), waiter);
        return await waiter.Task.ConfigureAwait(false);
    }

    public void Exit()
    {
        Waiter? next;
        lock (_gate)
        {
            next = Dequeue();
            if (next is null && --_active == 0)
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
            while (Dequeue() is { } waiter)
            {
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

    private Waiter? Dequeue()
    {
        if (_ring.First is not { } first)
        {
            return null;
        }

        var lane = first.Value;
        var waiter = lane.Waiters.First!.Value;
        Detach(waiter);
        if (lane.Ring is not null)
        {
            _ring.Remove(lane.Ring);
            lane.Ring = _ring.AddLast(lane);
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
