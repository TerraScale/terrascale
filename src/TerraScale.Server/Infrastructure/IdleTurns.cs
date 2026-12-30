namespace TerraScale.Server.Infrastructure;

public sealed class IdleTurns(TimeProvider timeProvider)
{
    private const double BusyShare = 0.6;

    private static readonly TimeSpan Sampling = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Turn = TimeSpan.FromMilliseconds(500);

    private long _turnStarted;

    public async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        if (_turnStarted != 0 && timeProvider.GetElapsedTime(_turnStarted, started) < Turn)
        {
            return;
        }

        do
        {
            var sampled = timeProvider.GetTimestamp();
            var used = Environment.CpuUsage.TotalTime;
            await Task.Delay(Sampling, timeProvider, cancellationToken);
            var share = (Environment.CpuUsage.TotalTime - used) / timeProvider.GetElapsedTime(sampled) / Environment.ProcessorCount;
            if (share < BusyShare)
            {
                break;
            }
        }
        while (timeProvider.GetElapsedTime(started) < LongestWait);

        _turnStarted = timeProvider.GetTimestamp();
    }
}
