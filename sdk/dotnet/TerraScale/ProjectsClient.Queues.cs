using System.Globalization;

namespace TerraScale;

public sealed partial class ProjectsClient
{
    public Task<ListProjectQueuesOutcome> ListQueuesAsync(
        string projectId,
        ProjectQueueListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ProjectQueueListOptions();
        var sort = options.Sort switch
        {
            ProjectQueueSort.Problems => "problems",
            ProjectQueueSort.Depth => "depth",
            ProjectQueueSort.Throughput => "throughput",
            ProjectQueueSort.Failures => "failures",
            ProjectQueueSort.Name => "name",
            var other => throw new ArgumentOutOfRangeException(nameof(options), other, "Unsupported queue sort order."),
        };
        return _transport.GetAsync<ProjectQueuesResponse, ListProjectQueuesOutcome>(
            SdkPath.WithQuery(
                $"{ProjectPath(projectId)}/queues",
                ("limit", options.Limit?.ToString(CultureInfo.InvariantCulture)),
                ("cursor", options.Cursor),
                ("database", options.Database),
                ("search", options.Search),
                ("sort", sort)),
            SdkWireJsonContext.Default.ProjectQueuesResponse,
            static body => body,
            cancellationToken);
    }

    public Task<GetProjectQueueMetricsOutcome> GetQueueMetricsAsync(
        string projectId,
        AnalyticsRange range,
        string? database = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(range.Value);
        return _transport.GetAsync<ProjectQueueMetricsResponse, GetProjectQueueMetricsOutcome>(
            SdkPath.WithQuery(
                $"{ProjectPath(projectId)}/queue-metrics",
                ("range", range.Value),
                ("database", database)),
            SdkWireJsonContext.Default.ProjectQueueMetricsResponse,
            static body => body,
            cancellationToken);
    }
}

public sealed partial class NativeQueueClient
{
    public Task<GetQueueMetricsOutcome> GetMetricsAsync(
        AnalyticsRange range,
        CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<GetQueueMetricsOutcome>(invalidName);
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(range.Value);
        return Transport.GetAsync<QueueMetricsResponse, GetQueueMetricsOutcome>(
            SdkPath.WithQuery($"{_path}/metrics", ("range", range.Value)),
            SdkWireJsonContext.Default.QueueMetricsResponse,
            static body => body,
            cancellationToken);
    }

    public Task<GetQueueErrorsOutcome> GetErrorsAsync(CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<GetQueueErrorsOutcome>(invalidName);
        }
        return Transport.GetAsync<QueueErrorsResponse, GetQueueErrorsOutcome>(
            $"{_path}/errors",
            SdkWireJsonContext.Default.QueueErrorsResponse,
            static body => body,
            cancellationToken);
    }
}
