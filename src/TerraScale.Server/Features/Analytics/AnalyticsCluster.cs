using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public readonly union AnalyticsJsonQueryOutcome(CachedAnalyticsJson, AnalyticsInvalidRange, AnalyticsStorageFailure);

public sealed record AnalyticsNodeCoverage(string Node, string Region);

public sealed record AnalyticsMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);

public sealed record AnalyticsCoverage(
    bool Complete,
    IReadOnlyList<AnalyticsNodeCoverage> Nodes,
    IReadOnlyList<AnalyticsMissingNode> Missing);

public sealed partial class AnalyticsCluster(
    AnalyticsConfig config,
    AnalyticsStore store,
    AnalyticsRollupStore rollups,
    PeerDiscovery discovery,
    AnalyticsPeerClient peers,
    TimeProvider timeProvider,
    EndpointNames names) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private const int MaxSharedReads = 1024;

    private static readonly TimeSpan ReuseFor = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan StaleFor = TimeSpan.FromSeconds(30);

    private readonly SingleFlightCache<QueryKey, ClusterRollupOutcome> _reads = new(
        timeProvider, ReuseFor, MaxSharedReads, static outcome => outcome switch
        {
            ClusterRollup => true,
            AnalyticsStorageFailure => false,
        }, StaleFor);

    private readonly SingleFlightCache<string, StorageBreakdownOutcome> _storageReads = new(
        timeProvider, ReuseFor, MaxSharedReads, static outcome => outcome switch
        {
            StorageBreakdown => true,
            AnalyticsStorageFailure => false,
        }, StaleFor);

    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    private readonly record struct QueryKey(string ProjectId, string Range, long EndEpoch, string? Database);

    private readonly union ClusterRollupOutcome(ClusterRollup, AnalyticsStorageFailure);

    public void Dispose() => _fanOut.Dispose();

    public ValueTask<AnalyticsJsonQueryOutcome> QueryAsync(
        string projectId,
        string? range,
        string? database,
        bool summary,
        CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => ValueTask.FromResult<AnalyticsJsonQueryOutcome>(invalid),
            AnalyticsWindow window => ReadAsync(projectId, window, database, summary, cancellationToken),
        };

    private ValueTask<AnalyticsJsonQueryOutcome> ReadAsync(string projectId, AnalyticsWindow window, string? database, bool summary, CancellationToken cancellationToken)
    {
        var key = new QueryKey(projectId, window.Range, window.EndEpoch, database);
        var rollup = _reads.GetOrStart(key, (Cluster: this, Window: window), static (state, query) =>
            state.Cluster.ReadClusterAsync(query.ProjectId, state.Window, query.Database, CancellationToken.None));
        var storage = _storageReads.GetOrStart(key.ProjectId, store, static (local, project) =>
            local.ComputeStorageAsync(project, CancellationToken.None));
        return rollup.IsCompletedSuccessfully && storage.IsCompletedSuccessfully
            ? ValueTask.FromResult(Response(key, summary, rollup.Result, storage.Result, names))
            : AwaitResponseAsync(key, summary, rollup, storage, names, cancellationToken);
    }

    private static async ValueTask<AnalyticsJsonQueryOutcome> AwaitResponseAsync(
        QueryKey key, bool summary, Task<ClusterRollupOutcome> rollup, Task<StorageBreakdownOutcome> storage, EndpointNames names, CancellationToken cancellationToken)
    {
        await Task.WhenAll(rollup, storage).WaitAsync(cancellationToken);
        return Response(key, summary, rollup.Result, storage.Result, names);
    }

    private static AnalyticsJsonQueryOutcome Response(QueryKey key, bool summary, ClusterRollupOutcome rollup, StorageBreakdownOutcome storage, EndpointNames names) =>
        (rollup, storage) switch
        {
            (_, AnalyticsStorageFailure failure) => failure,
            (AnalyticsStorageFailure failure, StorageBreakdown) => failure,
            (ClusterRollup cluster, StorageBreakdown measured) => cluster.Response(key, measured, summary, names),
        };

    private sealed class ClusterRollup(MetricsRollup rollup, AnalyticsCoverage coverage)
    {
        private readonly Lock _gate = new();
        private CachedResponse? _analytics;
        private CachedResponse? _summary;

        public MetricsRollup Rollup { get; } = rollup;
        public AnalyticsCoverage Coverage { get; } = coverage;

        public CachedAnalyticsJson Response(QueryKey key, StorageBreakdown storage, bool summary, EndpointNames names)
        {
            ref var slot = ref (summary ? ref _summary : ref _analytics);
            if (Volatile.Read(ref slot) is { } cached && cached.Storage == storage)
            {
                return cached.Payload;
            }

            lock (_gate)
            {
                if (slot is null || slot.Storage != storage)
                {
                    var payload = summary
                        ? CachedAnalyticsJson.Create(ToSummary(key.ProjectId, this, storage))
                        : CachedAnalyticsJson.Create(ToAnalytics(key.ProjectId, key.Database, this, storage, names));
                    Volatile.Write(ref slot, new CachedResponse(storage, payload));
                }

                return slot.Payload;
            }
        }

        private sealed record CachedResponse(StorageBreakdown Storage, CachedAnalyticsJson Payload);
    }
}
