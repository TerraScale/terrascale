using TerraScale.Server.Features.Analytics;

namespace TerraScale.Server.Features.Live;

public sealed class LiveUsageMeter(TimeProvider timeProvider, MetricsAggregator? aggregator = null)
{
    public bool Enabled => aggregator is not null;

    public LiveUsageCounter Start(string projectId, string? database, long bytesIn) =>
        new(this, projectId, database ?? string.Empty, Math.Max(0, bytesIn));

    public void Record(string projectId, string database, long frames, long bytesIn, long bytesOut)
    {
        if (aggregator is null || (frames <= 0 && bytesIn <= 0 && bytesOut <= 0))
        {
            return;
        }

        var minute = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        var totals = new MetricTotals
        {
            Requests = Math.Max(0, frames),
            Status2xx = Math.Max(0, frames),
            BytesIn = Math.Max(0, bytesIn),
            BytesOut = Math.Max(0, bytesOut),
        };
        var key = new MetricBucketKey(minute, projectId, database, EndpointGroups.Realtime, aggregator.Region);
        aggregator.Restore([new MetricDelta(key, totals)]);
    }
}

public sealed class LiveUsageCounter
{
    private readonly LiveUsageMeter _meter;
    private readonly string _projectId;
    private readonly string _database;
    private readonly Lock _lock = new();
    private long _frames;
    private long _bytes;
    private long _flushedFrames;
    private long _flushedBytes;
    private long _pendingBytesIn;

    internal LiveUsageCounter(LiveUsageMeter meter, string projectId, string database, long bytesIn)
    {
        _meter = meter;
        _projectId = projectId;
        _database = database;
        _pendingBytesIn = bytesIn;
    }

    public void AddFrame(long bytes)
    {
        Interlocked.Increment(ref _frames);
        Interlocked.Add(ref _bytes, Math.Max(0, bytes));
    }

    public void AddBytes(long bytes) => Interlocked.Add(ref _bytes, Math.Max(0, bytes));

    public void Flush()
    {
        long frames;
        long bytesOut;
        long bytesIn;
        lock (_lock)
        {
            var currentFrames = Interlocked.Read(ref _frames);
            var currentBytes = Interlocked.Read(ref _bytes);
            frames = currentFrames - _flushedFrames;
            bytesOut = currentBytes - _flushedBytes;
            bytesIn = _pendingBytesIn;
            _flushedFrames = currentFrames;
            _flushedBytes = currentBytes;
            _pendingBytesIn = 0;
        }

        _meter.Record(_projectId, _database, frames, bytesIn, bytesOut);
    }
}
