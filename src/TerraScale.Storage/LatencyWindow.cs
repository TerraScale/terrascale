namespace TerraScale.Storage;

public readonly record struct LatencySnapshot(double P50Ms, double P95Ms, double LastMs, int Samples, int WindowSeconds);

public sealed class LatencyWindow
{
    private readonly Lock _gate = new();
    private readonly Queue<Sample> _samples = new();
    private readonly TimeProvider _timeProvider;
    private readonly long _windowMs;
    private readonly int _capacity;

    public LatencyWindow(TimeSpan window, int capacity, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _windowMs = (long)window.TotalMilliseconds;
        _capacity = capacity;
        _timeProvider = timeProvider;
    }

    public void Record(double milliseconds)
    {
        if (!double.IsFinite(milliseconds))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            _samples.Enqueue(new Sample(now, milliseconds));
            Trim(now);
        }
    }

    public LatencySnapshot? Snapshot()
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        double[] values;
        double last = 0;
        long oldest;
        lock (_gate)
        {
            Trim(now);
            if (_samples.Count == 0)
            {
                return null;
            }

            values = new double[_samples.Count];
            oldest = _samples.Peek().AtMs;
            var i = 0;
            foreach (var sample in _samples)
            {
                values[i++] = sample.Milliseconds;
                last = sample.Milliseconds;
            }
        }

        Array.Sort(values);
        var covered = (int)Math.Clamp((now - oldest + 999) / 1000, 1, _windowMs / 1000);
        return new LatencySnapshot(Percentile(values, 0.50), Percentile(values, 0.95), Math.Round(last, 1), values.Length, covered);
    }

    public static double Percentile(double[] sorted, double quantile)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        if (sorted.Length == 0)
        {
            return 0;
        }

        var rank = quantile * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        return Math.Round(sorted[lower] + ((sorted[upper] - sorted[lower]) * (rank - lower)), 1);
    }

    private void Trim(long now)
    {
        var cutoff = now - _windowMs;
        while (_samples.Count > 0 && (_samples.Count > _capacity || _samples.Peek().AtMs < cutoff))
        {
            _samples.Dequeue();
        }
    }

    private readonly record struct Sample(long AtMs, double Milliseconds);
}
