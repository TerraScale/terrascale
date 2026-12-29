namespace TerraScale.Server.Features.Hosting.Background;

internal sealed class BackgroundLeaseRenewer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stopCts = new();
    private readonly CancellationTokenSource _workCts;
    private readonly Task _loopTask;
    private int _leaseLost;

    public BackgroundLeaseRenewer(
        TimeProvider time,
        TimeSpan leaseDuration,
        Func<CancellationToken, ValueTask<bool>> renewAsync,
        CancellationToken parentToken)
    {
        _workCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        var interval = ComputeInterval(leaseDuration);
        _loopTask = RunAsync(time, interval, renewAsync);
    }

    public CancellationToken WorkToken => _workCts.Token;

    public bool LeaseLost => Volatile.Read(ref _leaseLost) != 0;

    public async ValueTask StopAsync()
    {
        if (!_stopCts.IsCancellationRequested)
        {
            await _stopCts.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await _loopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _workCts.Dispose();
        _stopCts.Dispose();
    }

    private static TimeSpan ComputeInterval(TimeSpan leaseDuration)
    {
        var third = TimeSpan.FromTicks(Math.Max(1, leaseDuration.Ticks / 3));
        var floor = TimeSpan.FromMilliseconds(250);
        return third < floor ? floor : third;
    }

    private async Task RunAsync(
        TimeProvider time,
        TimeSpan interval,
        Func<CancellationToken, ValueTask<bool>> renewAsync)
    {
        try
        {
            while (!_stopCts.IsCancellationRequested)
            {
                await Task.Delay(interval, time, _stopCts.Token).ConfigureAwait(false);
                bool keep;
                try
                {
                    keep = await renewAsync(_stopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    continue;
                }

                if (!keep)
                {
                    Volatile.Write(ref _leaseLost, 1);
                    await _workCts.CancelAsync().ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (_stopCts.IsCancellationRequested)
        {
        }
    }
}
