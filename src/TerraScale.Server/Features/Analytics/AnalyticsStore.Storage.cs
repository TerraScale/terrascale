using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
    private const string ObjectsCollection = "objects";

    private const int ColdStatePageSize = 1000;

    public async ValueTask<StorageBreakdownOutcome> ComputeStorageAsync(string projectId, CancellationToken cancellationToken)
    {
        var databases = await systemStore.ListDatabasesAsync(projectId, cancellationToken);
        return databases switch
        {
            IReadOnlyList<DatabaseInfo> list => await ComputeFromDatabasesAsync(projectId, list, cancellationToken),
            SystemStorageError error => new AnalyticsStorageFailure(error.Message),
        };
    }

    public async ValueTask<AnalyticsFlushOutcome> RecordStorageSnapshotAsync(
        string projectId,
        StorageBreakdown storage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var bucket = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), 3600);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<AnalyticsFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText =
                        """
                        INSERT INTO storage_snapshots (bucket_epoch, project_id, hot_db_bytes, cold_db_bytes, blob_bytes)
                        VALUES (@bucket, @project, @hot, @cold, @blob)
                        ON CONFLICT(bucket_epoch, project_id) DO UPDATE SET
                            hot_db_bytes = excluded.hot_db_bytes,
                            cold_db_bytes = excluded.cold_db_bytes,
                            blob_bytes = excluded.blob_bytes;
                        """;
                    command.Parameters.AddWithValue("@bucket", bucket);
                    command.Parameters.AddWithValue("@project", projectId);
                    command.Parameters.AddWithValue("@hot", storage.HotDbBytes);
                    command.Parameters.AddWithValue("@cold", storage.ColdDbBytes);
                    command.Parameters.AddWithValue("@blob", storage.BlobBytes);
                    var rows = await command.ExecuteNonQueryAsync(ct);
                    return new AnalyticsFlushed(rows, 0, new Dictionary<string, long>(StringComparer.Ordinal));
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<StorageBreakdownOutcome> ComputeFromDatabasesAsync(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        CancellationToken cancellationToken)
    {
        var projectKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < databases.Count; i++)
        {
            projectKeys.Add(SystemStore.ProjectDbKey(projectId, databases[i].Name));
        }

        long hotBytes = 0;
        var hotKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (databaseKey, _, diskBytes) in engine.ListHotDatabases())
        {
            if (projectKeys.Contains(databaseKey))
            {
                hotBytes += Math.Max(0, diskBytes);
                hotKeys.Add(databaseKey);
            }
        }

        var coldBytes = await SumColdBytesAsync(projectId, projectKeys, hotKeys, cancellationToken);
        var blobs = await SumBlobBytesAsync(projectId, cancellationToken);
        return blobs switch
        {
            long blobBytes => new StorageBreakdown(hotBytes, coldBytes, blobBytes, hotBytes + coldBytes + blobBytes),
            AnalyticsStorageFailure failure => failure,
        };
    }

    private async ValueTask<long> SumColdBytesAsync(
        string projectId,
        HashSet<string> projectKeys,
        HashSet<string> hotKeys,
        CancellationToken cancellationToken)
    {
        if (tiering is null)
        {
            return 0;
        }

        var states = await tiering.ListPageByProjectAsync(projectId, ColdStatePageSize, cancellationToken);
        return states switch
        {
            IReadOnlyList<DatabaseStorageState> list => list
                .Where(state => string.Equals(state.Tier, StorageTier.Cold, StringComparison.Ordinal)
                    && projectKeys.Contains(state.DatabaseKey)
                    && !hotKeys.Contains(state.DatabaseKey))
                .Sum(static state => Math.Max(0, state.CompressedBytes)),
            TierStorageFailure => 0,
        };
    }

    private async ValueTask<BlobBytesOutcome> SumBlobBytesAsync(string projectId, CancellationToken cancellationToken)
    {
        var buckets = await systemStore.ListBucketsAsync(projectId, cancellationToken);
        return buckets switch
        {
            IReadOnlyList<BucketInfo> list => await SumObjectsAsync(list.Select(static bucket => bucket.Id).ToArray(), cancellationToken),
            SystemStorageError error => new AnalyticsStorageFailure(error.Message),
        };
    }

    private async ValueTask<BlobBytesOutcome> SumObjectsAsync(string[] bucketIds, CancellationToken cancellationToken)
    {
        long total = 0;
        for (var offset = 0; offset < bucketIds.Length; offset += QueryLimits.MaxInValues)
        {
            var chunk = bucketIds.AsSpan(offset, Math.Min(QueryLimits.MaxInValues, bucketIds.Length - offset)).ToArray();
            var request = new AggregateRequest(
                Where: new FilterNode(FilterOperator.In, "bucket_id", JsonSerializer.SerializeToElement(chunk, ServerJson.Options)),
                Metrics: [new AggregateMetric("total_bytes", AggregateFunction.Sum, "size_bytes")]);
            var result = await engine.AggregateAsync(SystemStore.SystemDb, ObjectsCollection, request, cancellationToken);
            var step = result switch
            {
                AggregateResponse response => (BlobBytesOutcome)ReadSum(response, "total_bytes"),
                CollectionNotFound => 0L,
                EngineValidationFailure v => new AnalyticsStorageFailure(v.Message),
                StorageFailure s => new AnalyticsStorageFailure(s.Detail),
            };
            switch (step)
            {
                case long bytes:
                    total += bytes;
                    break;
                case AnalyticsStorageFailure failure:
                    return failure;
            }
        }

        return total;
    }

    private static long ReadSum(AggregateResponse response, string metric)
    {
        if (response.Rows is not [var row, ..] || !row.TryGetValue(metric, out var element) || element.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return element.TryGetInt64(out var whole) ? whole : (long)element.GetDouble();
    }
}

public readonly union BlobBytesOutcome(long, AnalyticsStorageFailure);
