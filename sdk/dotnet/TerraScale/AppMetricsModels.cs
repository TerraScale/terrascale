namespace TerraScale;

public sealed record AppMetricsErrorCounts(
    long Client,
    long Server,
    long Timeout,
    long Limit,
    long Fault,
    long Other);

public sealed record AppMetricsDuration(
    double P50,
    double P95,
    double P99,
    double Avg,
    double Max,
    long Samples);

public sealed record AppMetricsTotals(
    long Requests,
    long Errors,
    AppMetricsErrorCounts ErrorsByKind,
    double ErrorRate,
    AppMetricsDuration DurationMs,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long ActiveStreams,
    long ActiveSockets,
    long PeakActiveStreams,
    long PeakActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters);

public sealed record AppMetricsPoint(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors,
    AppMetricsErrorCounts ErrorsByKind,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double AvgMs,
    double MaxMs,
    long LatencySamples,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long PeakActiveStreams,
    long PeakActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters);

public sealed record AppReleaseMetrics(
    string Version,
    AppMetricsTotals Totals,
    IReadOnlyList<AppMetricsPoint> Series);

public sealed record AppMetricsNodeCoverage(string Node, string Region);

public sealed record AppMetricsMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);

public sealed record AppMetricsCoverage(
    bool Complete,
    IReadOnlyList<AppMetricsNodeCoverage> Nodes,
    IReadOnlyList<AppMetricsMissingNode> Missing);

public sealed record AppInstanceNodeMetrics(
    string Node,
    int InstancesNow,
    long Calls,
    long Starts,
    long Hits,
    long StartFailures,
    long? StartP50Micros,
    long? StartP95Micros,
    long MemoryBytes,
    long EvictionsIdle,
    long EvictionsAge,
    long EvictionsMemory,
    long EvictionsDeploy,
    long EvictionsShutdown,
    long EvictionsEvicted,
    long EvictionsFault,
    long EvictionsMemoryLimit);

public sealed record AppMetricsResponse(
    string ProjectId,
    string App,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    long StepSeconds,
    AppMetricsTotals Totals,
    IReadOnlyList<AppMetricsPoint> Series,
    IReadOnlyList<AppReleaseMetrics> ByRelease,
    AppMetricsCoverage Coverage)
{
    public IReadOnlyList<AppInstanceNodeMetrics> InstanceNodes { get; init; } = [];
}

public readonly union AppMetricsOutcome(AppMetricsResponse, ApiFailure) : ISdkOutcome<AppMetricsOutcome>
{
    static AppMetricsOutcome ISdkOutcome<AppMetricsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed record PutAppAlertRuleRequest(
    bool Enabled = false,
    double ErrorRateLimit = 0.05,
    double P95DurationMsLimit = 2000.0,
    long MinRequests = 20,
    int SustainedMinutes = 5,
    int RecoveryMinutes = 2,
    bool DeadLetterEnabled = false,
    bool EmailEnabled = true,
    bool WebhookEnabled = true);

public sealed record AppAlertKindState(
    string Kind,
    string State,
    DateTimeOffset? Since,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastRecoveredAt,
    double? TriggeredValue,
    double? LastValue,
    double? LastLimit,
    DateTimeOffset? UpdatedAt);

public sealed record AppAlertRuleResponse(
    string ProjectId,
    string App,
    bool Enabled,
    double ErrorRateLimit,
    double P95DurationMsLimit,
    long MinRequests,
    int SustainedMinutes,
    int RecoveryMinutes,
    bool DeadLetterEnabled,
    bool EmailEnabled,
    bool WebhookEnabled,
    bool Configured,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    IReadOnlyList<AppAlertKindState>? States = null);

public readonly union AppAlertRuleOutcome(AppAlertRuleResponse, ApiFailure) : ISdkOutcome<AppAlertRuleOutcome>
{
    static AppAlertRuleOutcome ISdkOutcome<AppAlertRuleOutcome>.FromFailure(ApiFailure failure) => failure;
}
