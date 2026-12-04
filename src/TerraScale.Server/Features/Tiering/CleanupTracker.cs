namespace TerraScale.Server.Features.Tiering;

public sealed class CleanupTracker : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<Task> _pending = [];
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    public void Run(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Task task;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var token = _shutdown.Token;
            task = Task.Run(() => work(token), token);
            _pending.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_gate)
                {
                    _pending.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public Task WhenIdleAsync()
    {
        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pending];
        }

        return Task.WhenAll(pending);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
