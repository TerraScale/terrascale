namespace TerraScale.Sdk;

public sealed class AnalyticsClient
{
    private readonly SdkTransport _transport;

    internal AnalyticsClient(SdkTransport transport) => _transport = transport;

    public Task<GetAnalyticsOutcome> GetAnalyticsAsync(
        string projectId,
        AnalyticsRange range,
        string? database = null,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectAnalytics, GetAnalyticsOutcome>(
            SdkPath.WithQuery(
                $"{ProjectsClient.ProjectPath(projectId)}/analytics",
                ("range", RangeValue(range)),
                ("database", database)),
            SdkWireJsonContext.Default.ProjectAnalytics,
            static body => body,
            cancellationToken);

    public Task<GetMetricsSummaryOutcome> GetMetricsSummaryAsync(
        string projectId,
        AnalyticsRange range,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<MetricsSummary, GetMetricsSummaryOutcome>(
            SdkPath.WithQuery($"{ProjectsClient.ProjectPath(projectId)}/metrics/summary", ("range", RangeValue(range))),
            SdkWireJsonContext.Default.MetricsSummary,
            static body => body,
            cancellationToken);

    private static string RangeValue(AnalyticsRange range)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(range.Value);
        return range.Value;
    }
}
