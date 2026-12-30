using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueMetricsCluster
{
    private const int MaxPainted = 256;

    private readonly record struct ProjectQueuesKey(string ProjectId, string? Database, string? Search, ProjectQueueSort Sort, int Limit, string? Cursor, bool HideTenantHandles);

    private readonly record struct ProjectMetricsKey(string ProjectId, string? Range, string? Database, bool HideTenantHandles);

    private readonly FirstPaintCache<ProjectQueuesKey, ProjectQueuesQueryOutcome> _paintedQueues;
    private readonly FirstPaintCache<ProjectMetricsKey, ProjectQueueMetricsQueryOutcome> _paintedMetrics;

    internal async ValueTask<FirstPainted<ProjectQueuesQueryOutcome>> ReadProjectQueuesAsync(
        string projectId,
        string? database,
        string? search,
        ProjectQueueSort sort,
        int limit,
        string? cursor,
        bool hideTenantHandles,
        bool firstPaint,
        CancellationToken cancellationToken)
    {
        var key = new ProjectQueuesKey(projectId, database, search, sort, limit, cursor, hideTenantHandles);
        if (firstPaint)
        {
            return await _paintedQueues.PaintAsync(key, token => ReadAsync(true, token), token => ReadAsync(false, token), cancellationToken).ConfigureAwait(false);
        }

        var current = await ReadAsync(true, cancellationToken).ConfigureAwait(false);
        _paintedQueues.Remember(key, current);
        return new FirstPainted<ProjectQueuesQueryOutcome>(current, false);

        ValueTask<ProjectQueuesQueryOutcome> ReadAsync(bool askPeers, CancellationToken token) =>
            QueryProjectQueuesAsync(projectId, database, search, sort, limit, cursor, hideTenantHandles, askPeers, token);
    }

    internal async ValueTask<FirstPainted<ProjectQueueMetricsQueryOutcome>> ReadProjectMetricsAsync(
        string projectId,
        string? range,
        string? database,
        bool hideTenantHandles,
        bool firstPaint,
        CancellationToken cancellationToken)
    {
        var key = new ProjectMetricsKey(projectId, range, database, hideTenantHandles);
        if (firstPaint)
        {
            return await _paintedMetrics.PaintAsync(key, token => ReadAsync(true, token), token => ReadAsync(false, token), cancellationToken).ConfigureAwait(false);
        }

        var current = await ReadAsync(true, cancellationToken).ConfigureAwait(false);
        _paintedMetrics.Remember(key, current);
        return new FirstPainted<ProjectQueueMetricsQueryOutcome>(current, false);

        ValueTask<ProjectQueueMetricsQueryOutcome> ReadAsync(bool askPeers, CancellationToken token) =>
            QueryProjectMetricsAsync(projectId, range, database, hideTenantHandles, askPeers, token);
    }
}
