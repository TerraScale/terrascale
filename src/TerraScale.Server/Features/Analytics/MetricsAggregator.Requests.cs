namespace TerraScale.Server.Features.Analytics;

public sealed partial class MetricsAggregator
{
    internal async ValueTask RecordRequestAsync(
        string projectId,
        string? database,
        string endpointGroup,
        string region,
        int statusCode,
        long latencyUs,
        long bytesIn,
        long bytesOut,
        long rowsRead = 0,
        long rowsWritten = 0,
        long operations = 1)
    {
        var minute = CurrentMinuteEpoch();
        var key = new MetricBucketKey(minute, projectId, database ?? string.Empty, endpointGroup, region);
        var usage = new OriginUsage(operations, rowsRead, rowsWritten, 0, bytesIn, bytesOut);
        if (operations > 0 && EndpointGroups.IsBillable(endpointGroup) && QueueUsageAsync is { } queue
            && await queue(projectId, PeriodOf(minute), usage))
        {
            usage = default;
        }
        RecordCore(key, 1, statusCode, latencyUs, bytesIn, bytesOut, usage);
    }
}
