using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed class CachedAnalyticsJson
{
    private byte[]? _gzipBytes;
    private IResult? _httpResult;

    public CachedAnalyticsJson(byte[] rawUtf8, byte[]? gzipBytes = null)
    {
        ArgumentNullException.ThrowIfNull(rawUtf8);
        RawUtf8 = rawUtf8;
        _gzipBytes = gzipBytes;
    }

    public byte[] RawUtf8 { get; }

    public byte[]? GzipBytes =>
        RawUtf8.Length < ThresholdCompressionMiddleware.MinimumBytes
            ? null
            : Volatile.Read(ref _gzipBytes) ?? ComputeGzip();

    internal IResult GetOrCreateResult(Func<CachedAnalyticsJson, IResult> factory) =>
        Volatile.Read(ref _httpResult) ?? CreateResult(factory);

    private IResult CreateResult(Func<CachedAnalyticsJson, IResult> factory)
    {
        var created = factory(this);
        return Interlocked.CompareExchange(ref _httpResult, created, null) ?? created;
    }

    private byte[] ComputeGzip()
    {
        var compressed = CompressGzip(RawUtf8);
        return Interlocked.CompareExchange(ref _gzipBytes, compressed, null) ?? compressed;
    }

    private static byte[] CompressGzip(byte[] raw)
    {
        using var output = new MemoryStream(Math.Max(256, raw.Length / 4));
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return output.ToArray();
    }
}

public readonly union AnalyticsJsonQueryOutcome(CachedAnalyticsJson, AnalyticsInvalidRange, AnalyticsStorageFailure);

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
    private readonly ConcurrentDictionary<string, SharedStorage> _storageReads = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    public async ValueTask<AnalyticsQueryOutcome> QueryAnalyticsAsync(string projectId, string? range, string? database, CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildAnalyticsAsync(projectId, window, database, cancellationToken),
        };

    public ValueTask<AnalyticsJsonQueryOutcome> QueryAnalyticsJsonAsync(string projectId, string? range, string? database, CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => ValueTask.FromResult<AnalyticsJsonQueryOutcome>(invalid),
            AnalyticsWindow window => BuildAnalyticsJsonAsync(projectId, window, database, cancellationToken),
        };

    public async ValueTask<MetricsSummaryOutcome> QuerySummaryAsync(string projectId, string? range, CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildSummaryAsync(projectId, window, cancellationToken),
        };

    public async ValueTask<ClusterRollupOutcome> RollupAsync(string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        var (_, outcome) = await ReadSharedRollupAsync(projectId, window, database, cancellationToken);
        return outcome;
    }

    private ValueTask<(SharedRead Shared, ClusterRollupOutcome Outcome)> ReadSharedRollupAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var key = (projectId, window.Range, database ?? string.Empty);
        while (true)
        {
            var now = timeProvider.GetTimestamp();
            var found = _reads.TryGetValue(key, out var shared);
            if (found && shared!.ReusableAt(now))
            {
                return AwaitSharedRollupAsync(shared, cancellationToken);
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
            return AwaitSharedRollupAsync(fresh, cancellationToken);
        }
    }

    private static ValueTask<(SharedRead Shared, ClusterRollupOutcome Outcome)> AwaitSharedRollupAsync(
        SharedRead shared,
        CancellationToken cancellationToken)
    {
        var task = shared.Result;
        return task.IsCompletedSuccessfully
            ? ValueTask.FromResult((shared, task.Result))
            : FinishSharedRollupAsync(shared, task, cancellationToken);
    }

    private static async ValueTask<(SharedRead Shared, ClusterRollupOutcome Outcome)> FinishSharedRollupAsync(
        SharedRead shared,
        Task<ClusterRollupOutcome> task,
        CancellationToken cancellationToken) =>
        (shared, await task.WaitAsync(cancellationToken));

    private ValueTask<StorageBreakdownOutcome> ReadStorageCachedAsync(string projectId, CancellationToken cancellationToken)
    {
        while (true)
        {
            var now = timeProvider.GetTimestamp();
            var found = _storageReads.TryGetValue(projectId, out var shared);
            if (found && shared!.ReusableAt(now))
            {
                return AwaitSharedStorageAsync(shared, cancellationToken);
            }

            var fresh = new SharedStorage();
            if (found ? !_storageReads.TryUpdate(projectId, fresh, shared!) : !_storageReads.TryAdd(projectId, fresh))
            {
                continue;
            }

            if (_storageReads.Count > MaxSharedReads)
            {
                ForgetStorage(now);
            }

            _ = ComputeStorageAsync(fresh, projectId);
            return AwaitSharedStorageAsync(fresh, cancellationToken);
        }
    }

    private static ValueTask<StorageBreakdownOutcome> AwaitSharedStorageAsync(
        SharedStorage shared,
        CancellationToken cancellationToken)
    {
        var task = shared.Result;
        return task.IsCompletedSuccessfully
            ? ValueTask.FromResult(task.Result)
            : FinishSharedStorageAsync(task, cancellationToken);
    }

    private static async ValueTask<StorageBreakdownOutcome> FinishSharedStorageAsync(
        Task<StorageBreakdownOutcome> task,
        CancellationToken cancellationToken) =>
        await task.WaitAsync(cancellationToken);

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

    private async Task ComputeStorageAsync(SharedStorage read, string projectId)
    {
        try
        {
            var outcome = await store.ComputeStorageAsync(projectId, CancellationToken.None);
            read.Complete(outcome, outcome switch
            {
                StorageBreakdown => timeProvider.GetTimestamp() + (long)(ReuseFor.TotalSeconds * timeProvider.TimestampFrequency),
                AnalyticsStorageFailure => 0,
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _storageReads.TryRemove(new KeyValuePair<string, SharedStorage>(projectId, read));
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

    private void ForgetStorage(long now)
    {
        foreach (var (key, read) in _storageReads)
        {
            if (!read.ReusableAt(now))
            {
                _storageReads.TryRemove(new KeyValuePair<string, SharedStorage>(key, read));
            }
        }
    }

    private sealed class SharedStorage
    {
        private readonly TaskCompletionSource<StorageBreakdownOutcome> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _reusableUntil = long.MaxValue;

        public Task<StorageBreakdownOutcome> Result => _result.Task;

        public bool ReusableAt(long now) => !_result.Task.IsCompleted || now < Volatile.Read(ref _reusableUntil);

        public void Complete(StorageBreakdownOutcome outcome, long reusableUntil)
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

    private sealed class SharedRead
    {
        private sealed class CachedAnalytics(StorageBreakdown storage, ProjectAnalyticsResponse response)
        {
            private CachedAnalyticsJson? _json;

            public StorageBreakdown Storage { get; } = storage;

            public ProjectAnalyticsResponse Response { get; } = response;

            public CachedAnalyticsJson GetOrBuildJson() =>
                Volatile.Read(ref _json) ?? BuildJson();

            private CachedAnalyticsJson BuildJson()
            {
                var built = new CachedAnalyticsJson(JsonSerializer.SerializeToUtf8Bytes(Response, ServerJson.Options));
                return Interlocked.CompareExchange(ref _json, built, null) ?? built;
            }
        }

        private sealed record CachedSummary(StorageBreakdown Storage, MetricsSummaryResponse Response);

        private readonly TaskCompletionSource<ClusterRollupOutcome> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _reusableUntil = long.MaxValue;
        private CachedAnalytics? _analytics;
        private CachedSummary? _summary;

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

        public ProjectAnalyticsResponse GetOrBuildAnalytics(string projectId, string? database, ClusterRollup cluster, StorageBreakdown storage) =>
            GetOrBuildAnalyticsEntry(projectId, database, cluster, storage).Response;

        public CachedAnalyticsJson GetOrBuildAnalyticsJson(string projectId, string? database, ClusterRollup cluster, StorageBreakdown storage) =>
            GetOrBuildAnalyticsEntry(projectId, database, cluster, storage).GetOrBuildJson();

        private CachedAnalytics GetOrBuildAnalyticsEntry(string projectId, string? database, ClusterRollup cluster, StorageBreakdown storage)
        {
            var cached = Volatile.Read(ref _analytics);
            if (cached is not null && cached.Storage == storage)
            {
                return cached;
            }

            var built = new CachedAnalytics(storage, ToAnalytics(projectId, database, cluster, storage));
            Volatile.Write(ref _analytics, built);
            return built;
        }

        public MetricsSummaryResponse GetOrBuildSummary(string projectId, ClusterRollup cluster, StorageBreakdown storage)
        {
            var cached = Volatile.Read(ref _summary);
            if (cached is not null && cached.Storage == storage)
            {
                return cached.Response;
            }

            var built = ToSummary(projectId, cluster, storage);
            Volatile.Write(ref _summary, new CachedSummary(storage, built));
            return built;
        }
    }
}
