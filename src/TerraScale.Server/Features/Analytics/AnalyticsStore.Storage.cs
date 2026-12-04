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

    private const string DatabasesCollection = "databases";

    private const int DatabasePageSize = 200;

    public async ValueTask<StorageBreakdownOutcome> ComputeStorageAsync(string projectId, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        while (true)
        {
            var page = await engine.QueryAsync(
                SystemStore.SystemDb,
                DatabasesCollection,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(projectId, ServerJson.Options)),
                    Sort: [new SortSpec("id")],
                    Select: ["name"],
                    Limit: DatabasePageSize,
                    Offset: names.Count),
                cancellationToken);
            var (batch, failure) = page switch
            {
                QueryResponse response => (response.Items.Select(static item => SystemDocuments.ReadRequiredString(item, "name")).ToArray(), (AnalyticsStorageFailure?)null),
                CollectionNotFound => ([], null),
                EngineValidationFailure v => ([], new AnalyticsStorageFailure(v.Message)),
                StorageFailure s => ([], new AnalyticsStorageFailure(s.Detail)),
            };
            if (failure is { } failed)
            {
                return failed;
            }

            names.AddRange(batch);
            if (batch.Length < DatabasePageSize)
            {
                return await ComputeFromDatabasesAsync(projectId, names, cancellationToken);
            }
        }
    }

    public static long DatabaseFileBytes(string path) => FileBytes(path) + FileBytes(path + "-wal");

    private async ValueTask<StorageBreakdownOutcome> ComputeFromDatabasesAsync(
        string projectId,
        List<string> databaseNames,
        CancellationToken cancellationToken)
    {
        var projectKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < databaseNames.Count; i++)
        {
            projectKeys.Add(SystemStore.ProjectDbKey(projectId, databaseNames[i]));
        }

        var resident = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (databaseKey, _, _) in engine.ListHotDatabases())
        {
            resident.Add(databaseKey);
        }

        var coldStates = await ListColdStatesAsync(projectId, projectKeys, resident, cancellationToken);
        long hotBytes = 0;
        foreach (var databaseKey in projectKeys)
        {
            if (!coldStates.ContainsKey(databaseKey))
            {
                hotBytes += DatabaseFileBytes(engine.ResolveDatabasePath(databaseKey));
            }
        }

        var coldBytes = coldStates.Values.Sum();
        var blobs = await SumBlobBytesAsync(projectId, cancellationToken);
        return blobs switch
        {
            long blobBytes => new StorageBreakdown(hotBytes, coldBytes, blobBytes, hotBytes + coldBytes + blobBytes),
            AnalyticsStorageFailure failure => failure,
        };
    }

    private async ValueTask<Dictionary<string, long>> ListColdStatesAsync(
        string projectId,
        HashSet<string> projectKeys,
        HashSet<string> resident,
        CancellationToken cancellationToken)
    {
        var cold = new Dictionary<string, long>(StringComparer.Ordinal);
        if (tiering is null)
        {
            return cold;
        }

        var states = await tiering.ListPageByProjectAsync(projectId, ColdStatePageSize, cancellationToken);
        var list = states switch
        {
            IReadOnlyList<DatabaseStorageState> found => found,
            TierStorageFailure => [],
        };
        foreach (var state in list)
        {
            if (string.Equals(state.Tier, StorageTier.Cold, StringComparison.Ordinal)
                && projectKeys.Contains(state.DatabaseKey)
                && !resident.Contains(state.DatabaseKey))
            {
                cold[state.DatabaseKey] = Math.Max(0, state.CompressedBytes);
            }
        }

        return cold;
    }

    private static long FileBytes(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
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
            var (bytes, failure) = step switch
            {
                long sum => (sum, (AnalyticsStorageFailure?)null),
                AnalyticsStorageFailure failed => (0L, failed),
            };
            if (failure is { } stopped)
            {
                return stopped;
            }

            total += bytes;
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
