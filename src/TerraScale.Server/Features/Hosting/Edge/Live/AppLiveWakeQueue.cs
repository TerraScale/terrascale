using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal sealed record AppLiveWakeBatch(
    string EventKind,
    IReadOnlyList<AppLiveChangeItem>? Changes,
    AppRoomMessage? Message,
    bool IsCatchup);

internal sealed class AppLiveWakeQueue(int maxMergedChanges)
{
    private readonly record struct ChangeKey(string Database, string Collection, string Id);

    private readonly Lock _lock = new();
    private readonly List<AppLiveChangeItem> _changes = [];
    private readonly Dictionary<ChangeKey, int> _changeIndex = [];
    private AppRoomMessage? _message;
    private bool _hasChangeWake;
    private bool _isCatchupOnly;
    private bool _pending;
    private bool _running;
    private bool _closed;

    public AppLiveWakeBatch? EnqueueChange(AppLiveChangeItem item)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return null;
            }

            AddChangeLocked(item);
            _hasChangeWake = true;
            _isCatchupOnly = false;
            return TryStartLocked();
        }
    }

    public AppLiveWakeBatch? EnqueueChanges(IReadOnlyList<AppLiveChangeItem> items, bool isCatchup)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return null;
            }

            if (!_pending)
            {
                _isCatchupOnly = isCatchup;
            }
            else if (!isCatchup)
            {
                _isCatchupOnly = false;
            }

            for (var i = 0; i < items.Count; i++)
            {
                AddChangeLocked(items[i]);
            }

            _hasChangeWake = true;
            return TryStartLocked();
        }
    }

    public AppLiveWakeBatch? EnqueueOpaqueChange(bool isCatchup)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return null;
            }

            if (!_pending)
            {
                _isCatchupOnly = isCatchup;
            }
            else if (!isCatchup)
            {
                _isCatchupOnly = false;
            }

            _hasChangeWake = true;
            return TryStartLocked();
        }
    }

    public AppLiveWakeBatch? EnqueueMessage(AppRoomMessage message)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return null;
            }

            _message = message;
            _isCatchupOnly = false;
            return TryStartLocked();
        }
    }

    public AppLiveWakeBatch? CompleteAndTakeNext()
    {
        lock (_lock)
        {
            if (_closed || !_pending)
            {
                _running = false;
                return null;
            }

            return PopBatchLocked();
        }
    }

    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
            _pending = false;
            _changes.Clear();
            _changeIndex.Clear();
            _message = null;
            _hasChangeWake = false;
        }
    }

    private void AddChangeLocked(AppLiveChangeItem item)
    {
        var key = new ChangeKey(item.Database, item.Collection, item.Id);
        if (_changeIndex.TryGetValue(key, out var existing))
        {
            _changes[existing] = item;
            return;
        }

        if (_changes.Count < maxMergedChanges)
        {
            _changeIndex[key] = _changes.Count;
            _changes.Add(item);
        }
    }

    private AppLiveWakeBatch? TryStartLocked()
    {
        _pending = true;
        if (_running)
        {
            return null;
        }

        _running = true;
        return PopBatchLocked();
    }

    private AppLiveWakeBatch PopBatchLocked()
    {
        _pending = false;
        IReadOnlyList<AppLiveChangeItem>? changes = null;
        if (_hasChangeWake)
        {
            changes = _changes.Count == 0 ? [] : _changes.ToArray();
            _changes.Clear();
            _changeIndex.Clear();
        }

        var message = _message;
        _message = null;
        var hasChange = _hasChangeWake;
        _hasChangeWake = false;
        var catchup = _isCatchupOnly;
        _isCatchupOnly = false;
        var eventKind = hasChange ? "change" : "message";
        return new AppLiveWakeBatch(eventKind, changes, message, catchup);
    }
}

internal sealed class AppLiveRenderLimiter
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    public ValueTask<bool> EnterAsync(AppKey key, int limit, CancellationToken cancellationToken)
    {
        var max = Math.Max(1, limit);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(false);
        }

        TaskCompletionSource<bool> waiter;
        var appId = key.Id;
        lock (_lock)
        {
            if (!_gates.TryGetValue(appId, out var gate))
            {
                gate = new Gate();
                _gates[appId] = gate;
            }

            if (gate.Active < max)
            {
                gate.Active++;
                return ValueTask.FromResult(true);
            }

            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gate.Waiters.Enqueue(waiter);
        }

        return WaitAsync(appId, waiter, cancellationToken);
    }

    public void Exit(AppKey key) => ExitById(key.Id);

    private async ValueTask<bool> WaitAsync(string appId, TaskCompletionSource<bool> waiter, CancellationToken cancellationToken)
    {
        using var reg = cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false), waiter);
        var granted = await waiter.Task.ConfigureAwait(false);
        if (!granted)
        {
            CleanupIfEmpty(appId);
            return false;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ExitById(appId);
            return false;
        }

        return true;
    }

    private void ExitById(string appId)
    {
        lock (_lock)
        {
            if (!_gates.TryGetValue(appId, out var gate))
            {
                return;
            }

            while (gate.Waiters.Count > 0)
            {
                var candidate = gate.Waiters.Dequeue();
                if (candidate.TrySetResult(true))
                {
                    return;
                }
            }

            gate.Active = Math.Max(0, gate.Active - 1);
            if (gate.Active == 0 && gate.Waiters.Count == 0)
            {
                _gates.Remove(appId);
            }
        }
    }

    private void CleanupIfEmpty(string appId)
    {
        lock (_lock)
        {
            if (_gates.TryGetValue(appId, out var gate) && gate.Active == 0)
            {
                while (gate.Waiters.Count > 0 && gate.Waiters.Peek().Task.IsCompleted)
                {
                    gate.Waiters.Dequeue();
                }

                if (gate.Waiters.Count == 0)
                {
                    _gates.Remove(appId);
                }
            }
        }
    }

    private sealed class Gate
    {
        public int Active;
        public readonly Queue<TaskCompletionSource<bool>> Waiters = [];
    }
}
