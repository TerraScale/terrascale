using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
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
            projectKeys.Add(SystemStore.ResolveEngineKey(projectId, databaseNames[i]));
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
        var stats = await fileCatalog.GetProjectStatsAsync(projectId, cancellationToken);
        return stats switch
        {
            ProjectFileStats s => s.TotalBytes,
            FileCatalogStorageError error => new AnalyticsStorageFailure(error.Message),
        };
    }
}

public readonly union BlobBytesOutcome(long, AnalyticsStorageFailure);
