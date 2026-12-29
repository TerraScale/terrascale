namespace TerraScale.Server.Features.Hosting.Background;

internal sealed class BackgroundWakeSignal
{
    private readonly Lock _gate = new();
    private TaskCompletionSource _tcs = NewSource();
    private bool _signaled;

    public void Signal()
    {
        TaskCompletionSource toComplete;
        lock (_gate)
        {
            _signaled = true;
            toComplete = _tcs;
            _tcs = NewSource();
        }

        toComplete.TrySetResult();
    }

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_gate)
        {
            if (_signaled)
            {
                _signaled = false;
                return Task.CompletedTask;
            }

            waitTask = _tcs.Task;
        }

        return waitTask.WaitAsync(cancellationToken);
    }

    public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_gate)
        {
            if (_signaled)
            {
                _signaled = false;
                return;
            }

            waitTask = _tcs.Task;
        }

        if (timeout <= TimeSpan.Zero)
        {
            return;
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = Task.Delay(timeout, time, delayCts.Token);
        var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
        if (completed == waitTask)
        {
            await delayCts.CancelAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _signaled = false;
            }

            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static TaskCompletionSource NewSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
