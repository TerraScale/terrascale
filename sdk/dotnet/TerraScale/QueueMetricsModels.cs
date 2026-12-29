namespace TerraScale;

public enum ProjectQueueSort
{
    Problems,
    Depth,
    Throughput,
    Failures,
    Name,
}

public sealed record ProjectQueueListOptions(
    int? Limit = null,
    string? Cursor = null,
    string? Database = null,
    string? Search = null,
    ProjectQueueSort Sort = ProjectQueueSort.Problems);

public sealed record QueuePercentiles(
    double? P50Ms,
    double? P95Ms,
    double? P99Ms,
    long Samples);

public sealed record QueueMetricTotals(
    long Sent,
    long Received,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long Replayed,
    long Purged,
    long BytesSent,
    QueuePercentiles WaitMs,
    QueuePercentiles ProcessMs);

public sealed record QueueMetricsSeriesPoint(
    DateTimeOffset BucketStart,
    long Sent,
    long Received,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long Replayed,
    long Purged,
    long BytesSent,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long? OldestReadyAgeMs,
    DateTimeOffset? LastReceivedAt,
    QueuePercentiles WaitMs,
    QueuePercentiles ProcessMs)
{
    public bool? HasGauge { get; init; }
}

public sealed record QueueRankingItem(
    string Database,
    string Name,
    long Sent,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long BytesSent,
    double? WaitP95Ms,
    double? ProcessP95Ms,
    long Ready,
    long Dead);

public sealed record ProjectQueueEntry(
    string Database,
    string Name,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long? OldestReadyAgeMs,
    DateTimeOffset? LastReceivedAt,
    long Sent24h,
    long Received24h,
    long Acknowledged24h,
    long Retried24h,
    long LeasesExpired24h,
    long DeadLettered24h,
    long Replayed24h,
    long Purged24h,
    long BytesSent24h,
    double? WaitP95Ms,
    double? ProcessP95Ms,
    DateTimeOffset ObservedAt,
    IReadOnlyList<long>? SentHourly24h = null)
{
    public long? ExpiredLeases { get; init; }
    public DateTimeOffset? OldestExpiredLeaseAt { get; init; }
    public int? MaxAttempts { get; init; }
    public int? VisibilitySeconds { get; init; }
}

public sealed record ProjectQueueOther(
    long Sent24h,
    long Acknowledged24h,
    long DeadLettered24h,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead);

public sealed record ProjectQueuesResponse(
    string ProjectId,
    IReadOnlyList<ProjectQueueEntry> Queues,
    string? NextCursor,
    DateTimeOffset? ObservedAt,
    AnalyticsCoverage? Coverage = null,
    ProjectQueueOther? Other = null);

public sealed record ProjectQueueMetricsResponse(
    string ProjectId,
    string Range,
    string? Database,
    DateTimeOffset? ObservedAt,
    QueueMetricTotals Totals,
    QueueMetricTotals PreviousTotals,
    IReadOnlyList<QueueMetricsSeriesPoint> Series,
    IReadOnlyList<QueueRankingItem> TopByVolume,
    IReadOnlyList<QueueRankingItem> TopByFailures,
    IReadOnlyList<QueueRankingItem> TopByWaitingTime,
    AnalyticsCoverage? Coverage = null);

public sealed record QueueMetricsResponse(
    string ProjectId,
    string Database,
    string Queue,
    string Range,
    DateTimeOffset? ObservedAt,
    QueueMetricTotals Totals,
    QueueMetricTotals PreviousTotals,
    IReadOnlyList<QueueMetricsSeriesPoint> Series,
    AnalyticsCoverage? Coverage = null);

public sealed record QueueErrorGroup(
    string Signature,
    int Count,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    string ExampleMessageId,
    string? ExampleError = null);

public sealed record QueueErrorsResponse(
    string ProjectId,
    string Database,
    string Queue,
    int Scanned,
    bool Truncated,
    IReadOnlyList<QueueErrorGroup> Groups);

public readonly union ListProjectQueuesOutcome(ProjectQueuesResponse, ApiFailure) : ISdkOutcome<ListProjectQueuesOutcome>
{
    static ListProjectQueuesOutcome ISdkOutcome<ListProjectQueuesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetProjectQueueMetricsOutcome(ProjectQueueMetricsResponse, ApiFailure) : ISdkOutcome<GetProjectQueueMetricsOutcome>
{
    static GetProjectQueueMetricsOutcome ISdkOutcome<GetProjectQueueMetricsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetQueueMetricsOutcome(QueueMetricsResponse, ApiFailure) : ISdkOutcome<GetQueueMetricsOutcome>
{
    static GetQueueMetricsOutcome ISdkOutcome<GetQueueMetricsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetQueueErrorsOutcome(QueueErrorsResponse, ApiFailure) : ISdkOutcome<GetQueueErrorsOutcome>
{
    static GetQueueErrorsOutcome ISdkOutcome<GetQueueErrorsOutcome>.FromFailure(ApiFailure failure) => failure;
}
