using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Live;

public sealed class LiveUsageMeter(TimeProvider timeProvider, MetricsAggregator? aggregator = null)
{
    private static readonly string UnmatchedRealtime = EndpointNames.UnknownPrefix + EndpointGroups.Realtime;

    public bool Enabled => aggregator is not null;

    public LiveUsageCounter? Start(HttpContext context, string projectId, string database) =>
        Enabled && context.Features.Get<CountingResponseBodyFeature>() is { } response
            ? new(this, projectId, database, ParsedDatabaseRouteFeature.GetOrParse(context)?.EndpointKey ?? UnmatchedRealtime, response, context.Request.ContentLength ?? (context.Request.Body as CountingStream)?.BytesRead ?? 0)
            : null;

    public void Record(string projectId, string database, string endpoint, long operations, long frames, long bytesIn, long bytesOut)
    {
        if (aggregator is null || (operations <= 0 && frames <= 0 && bytesIn <= 0 && bytesOut <= 0))
        {
            return;
        }

        var minute = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 60);
        var key = new MetricBucketKey(minute, projectId, database, EndpointGroups.Realtime, aggregator.Region, endpoint);
        aggregator.Record(key, operations, StatusCodes.Status200OK, 0, bytesIn, bytesOut,
            new OriginUsage(operations, 0, 0, Math.Max(0, frames), bytesIn, bytesOut));
    }
}

public sealed class LiveUsageCounter(
    LiveUsageMeter meter, string projectId, string database, string endpoint, CountingResponseBodyFeature response, long bytesIn)
{
    private readonly Lock _lock = new();
    private long _frames;
    private long _flushedBytes;
    private bool _opening = true;

    public void AddFrame()
    {
        Interlocked.Increment(ref _frames);
        if (Volatile.Read(ref _opening)) { Flush(); }
    }

    public void Flush()
    {
        lock (_lock)
        {
            var written = response.BytesWritten;
            meter.Record(projectId, database, endpoint, _opening ? 1 : 0, Interlocked.Exchange(ref _frames, 0),
                _opening ? bytesIn : 0, written - _flushedBytes);
            _flushedBytes = written;
            _opening = false;
        }
    }
}
