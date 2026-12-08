using System.Collections.Concurrent;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Analytics;

public sealed record AnalyticsNodeCoverage(string Node, string Region);

public sealed record AnalyticsMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);

public sealed record AnalyticsCoverage(
    bool Complete,
    IReadOnlyList<AnalyticsNodeCoverage> Nodes,
    IReadOnlyList<AnalyticsMissingNode> Missing);

public sealed record ClusterRollup(MetricsRollup Rollup, AnalyticsCoverage Coverage);

public readonly union ClusterRollupOutcome(ClusterRollup, AnalyticsStorageFailure);

public sealed partial class AnalyticsCluster(
    AnalyticsConfig config,
    AnalyticsStore store,
    AnalyticsRollupStore rollups,
    PeerDiscovery discovery,
    AnalyticsPeerClient peers,
    TimeProvider timeProvider) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private const int MaxSharedReads = 1024;

    private static readonly TimeSpan ReuseFor = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<(string Project, string Range, string Database), SharedRead> _reads = new();
    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    public async ValueTask<AnalyticsQueryOutcome> QueryAnalyticsAsync(string projectId, string? range, string? database, CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildAnalyticsAsync(projectId, window, database, cancellationToken),
        };

    public async ValueTask<MetricsSummaryOutcome> QuerySummaryAsync(string projectId, string? range, CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildSummaryAsync(projectId, window, cancellationToken),
        };

    public async ValueTask<ClusterRollupOutcome> RollupAsync(string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        var key = (projectId, window.Range, database ?? string.Empty);
        while (true)
        {
            var now = timeProvider.GetTimestamp();
            var found = _reads.TryGetValue(key, out var shared);
            if (found && shared!.ReusableAt(now))
            {
                return await shared.Result.WaitAsync(cancellationToken);
            }

            var fresh = new SharedRead();
            if (found ? !_reads.TryUpdate(key, fresh, shared!) : !_reads.TryAdd(key, fresh))
            {
                continue;
            }

            if (_reads.Count > MaxSharedReads)
            {
                Forget(now);
            }

            _ = ComputeAsync(fresh, key, projectId, window, database);
            return await fresh.Result.WaitAsync(cancellationToken);
        }
    }

    public void Dispose() => _fanOut.Dispose();

    private async Task ComputeAsync(SharedRead read, (string, string, string) key, string projectId, AnalyticsWindow window, string? database)
    {
        try
        {
            var outcome = await ReadClusterAsync(projectId, window, database, CancellationToken.None);
            read.Complete(outcome, outcome switch
            {
                ClusterRollup => timeProvider.GetTimestamp() + (long)(ReuseFor.TotalSeconds * timeProvider.TimestampFrequency),
                AnalyticsStorageFailure => 0,
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _reads.TryRemove(new KeyValuePair<(string, string, string), SharedRead>(key, read));
            read.Fail(ex);
        }
    }

    private void Forget(long now)
    {
        foreach (var (key, read) in _reads)
        {
            if (!read.ReusableAt(now))
            {
                _reads.TryRemove(new KeyValuePair<(string, string, string), SharedRead>(key, read));
            }
        }
    }

    private sealed class SharedRead
    {
        private readonly TaskCompletionSource<ClusterRollupOutcome> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _reusableUntil = long.MaxValue;

        public Task<ClusterRollupOutcome> Result => _result.Task;

        public bool ReusableAt(long now) => !_result.Task.IsCompleted || now < Volatile.Read(ref _reusableUntil);

        public void Complete(ClusterRollupOutcome outcome, long reusableUntil)
        {
            Volatile.Write(ref _reusableUntil, reusableUntil);
            _result.SetResult(outcome);
        }

        public void Fail(Exception exception)
        {
            Volatile.Write(ref _reusableUntil, 0);
            _result.SetException(exception);
        }
    }
}
