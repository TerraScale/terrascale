namespace TerraScale.Server.Features.Hosting.Background;

internal sealed class BackgroundScheduler(
    BackgroundOptions options,
    Func<bool>? isWebPressured = null)
{
    private sealed record WorkItem(string AppId, int AppLimit, Func<CancellationToken, ValueTask> Execute, Action? OnDropped);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<WorkItem>> _pending = new(StringComparer.Ordinal);
    private readonly Queue<string> _readyApps = new();
    private readonly HashSet<string> _readySet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _runningByApp = new(StringComparer.Ordinal);
    private readonly List<Task> _inFlight = [];
    private int _runningTotal;
    private int _waitingForCapacity;
    private CancellationToken _stoppingToken;
    private CancellationToken _workToken;

    public int RunningTotal => Volatile.Read(ref _runningTotal);

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var queue in _pending.Values)
                {
                    count += queue.Count;
                }

                return count;
            }
        }
    }

    public int RunningForApp(string appId)
    {
        lock (_gate)
        {
            return _runningByApp.GetValueOrDefault(appId);
        }
    }

    public void Bind(CancellationToken stoppingToken, CancellationToken workToken)
    {
        _stoppingToken = stoppingToken;
        _workToken = workToken;
    }

    internal sealed class Reservation(BackgroundScheduler scheduler, string appId) : IDisposable
    {
        private int _used;

        public void Start(Func<CancellationToken, ValueTask> execute)
        {
            if (Interlocked.Exchange(ref _used, 1) == 0)
            {
                scheduler.StartItems([new WorkItem(appId, 1, execute, null)]);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _used, 1) == 0)
            {
                scheduler.Release(appId);
            }
        }
    }

    public Reservation? Reserve(string appId, int appLimit)
    {
        lock (_gate)
        {
            if (_stoppingToken.IsCancellationRequested || !HasCapacityForApp(appId, appLimit))
            {
                return null;
            }

            _runningByApp[appId] = _runningByApp.GetValueOrDefault(appId) + 1;
            _runningTotal++;
            return new Reservation(this, appId);
        }
    }

    public bool TryEnqueue(string appId, int appLimit, Func<CancellationToken, ValueTask> execute, Action? onDropped = null)
    {
        var effectiveLimit = Math.Clamp(appLimit, 1, Math.Max(1, options.MaxConcurrentPerApp));
        List<WorkItem>? toStart;
        lock (_gate)
        {
            if (PendingCount >= Math.Max(64, options.MaxConcurrentPerServer * 4))
            {
                onDropped?.Invoke();
                return false;
            }
            if (!_pending.TryGetValue(appId, out var queue))
            {
                queue = new Queue<WorkItem>();
                _pending[appId] = queue;
            }

            queue.Enqueue(new WorkItem(appId, effectiveLimit, execute, onDropped));
            if (_readySet.Add(appId))
            {
                _readyApps.Enqueue(appId);
            }

            toStart = DequeueRunnableLocked();
        }

        StartItems(toStart);
        return true;
    }

    public void Pump()
    {
        List<WorkItem>? toStart;
        lock (_gate)
        {
            toStart = DequeueRunnableLocked();
        }

        StartItems(toStart);
    }

    public bool HasCapacityForApp(string appId, int appLimit)
    {
        if (isWebPressured?.Invoke() == true)
        {
            return false;
        }

        var effectiveLimit = Math.Clamp(appLimit, 1, Math.Max(1, options.MaxConcurrentPerApp));
        lock (_gate)
        {
            return _runningTotal < Math.Max(1, options.MaxConcurrentPerServer)
                && _runningByApp.GetValueOrDefault(appId) < effectiveLimit;
        }
    }

    public async Task DrainAsync()
    {
        Task[] snapshot;
        lock (_gate)
        {
            foreach (var queue in _pending.Values)
            {
                while (queue.TryDequeue(out var dropped))
                {
                    dropped.OnDropped?.Invoke();
                }
            }

            _pending.Clear();
            _readyApps.Clear();
            _readySet.Clear();
            snapshot = [.. _inFlight];
        }

        if (snapshot.Length > 0)
        {
            await Task.WhenAll(snapshot).ConfigureAwait(false);
        }
    }

    private List<WorkItem>? DequeueRunnableLocked()
    {
        var serverLimit = Math.Max(1, options.MaxConcurrentPerServer);
        var checkedCount = 0;
        var initialReady = _readyApps.Count;
        List<WorkItem>? started = null;

        while (_runningTotal < serverLimit && _readyApps.Count > 0 && checkedCount < initialReady)
        {
            if (isWebPressured?.Invoke() == true)
            {
                Volatile.Write(ref _waitingForCapacity, 1);
                break;
            }

            Volatile.Write(ref _waitingForCapacity, 0);
            var appId = _readyApps.Dequeue();
            _readySet.Remove(appId);
            checkedCount++;

            if (!_pending.TryGetValue(appId, out var queue) || queue.Count == 0)
            {
                _pending.Remove(appId);
                continue;
            }

            var item = queue.Peek();
            var runningApp = _runningByApp.GetValueOrDefault(appId);
            if (runningApp >= item.AppLimit)
            {
                if (_readySet.Add(appId))
                {
                    _readyApps.Enqueue(appId);
                }

                continue;
            }

            queue.Dequeue();
            if (queue.Count > 0)
            {
                if (_readySet.Add(appId))
                {
                    _readyApps.Enqueue(appId);
                }
            }
            else
            {
                _pending.Remove(appId);
            }

            _runningTotal++;
            _runningByApp[appId] = runningApp + 1;
            started ??= [];
            started.Add(item);
            checkedCount = 0;
            initialReady = _readyApps.Count;
        }

        return started;
    }

    private void StartItems(List<WorkItem>? items)
    {
        if (items is null)
        {
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var task = Task.Run(() => RunItemAsync(item));
            lock (_gate)
            {
                _inFlight.Add(task);
            }
        }
    }

    private async Task RunItemAsync(WorkItem item)
    {
        try
        {
            await item.Execute(_workToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_workToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
        finally
        {
            Release(item.AppId);
        }
    }

    private void Release(string appId)
    {
        List<WorkItem>? toStart;
        lock (_gate)
        {
            _runningTotal = Math.Max(0, _runningTotal - 1);
            if (_runningByApp.TryGetValue(appId, out var current) && current > 1)
            {
                _runningByApp[appId] = current - 1;
            }
            else
            {
                _runningByApp.Remove(appId);
            }

            RemoveCompletedLocked();
            toStart = DequeueRunnableLocked();
        }

        StartItems(toStart);
    }

    private void RemoveCompletedLocked()
    {
        for (var i = _inFlight.Count - 1; i >= 0; i--)
        {
            if (_inFlight[i].IsCompleted)
            {
                _inFlight.RemoveAt(i);
            }
        }
    }

    public bool IsWaitingForPressureRelief => Volatile.Read(ref _waitingForCapacity) != 0;
}
