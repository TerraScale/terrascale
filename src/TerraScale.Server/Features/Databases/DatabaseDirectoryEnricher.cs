using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

internal static class DatabaseDirectoryEnricher
{
    internal static async ValueTask<IResult> EnrichAndRespondAsync(
        SystemStore systemStore,
        ServerConfig config,
        PeerDiscovery discovery,
        AnalyticsStore? analytics,
        ReplicationCoordinator? replication,
        string projectId,
        DatabaseDirectorySlice slice,
        CancellationToken cancellationToken)
    {
        if (slice.Items.Count == 0)
        {
            return Results.Json(new DatabaseDirectoryPage([], slice.NextCursor, slice.Total), ServerJson.Options);
        }

        var knownRegions = DatabaseRegions.KnownRegions(config, discovery);
        IReadOnlyDictionary<string, DatabaseStorageSummary>? storageMap = null;
        IReadOnlyDictionary<string, DatabaseTrafficSummary>? trafficMap = null;
        IReadOnlyDictionary<string, TenantDirectorySummary>? tenantMap = null;

        Task<DatabaseStorageSummaryBatchOutcome>? storageTask = null;
        Task<DatabaseDirectoryMetricsOutcome>? trafficTask = null;
        Task<TenantDirectorySummaryBatchOutcome>? tenantTask = null;

        if (slice.Items.Count <= SystemStore.MaxDirectoryTenantBatch && HasTenantDatabases(slice.Items))
        {
            tenantTask = systemStore.BatchTenantSummariesAsync(projectId, slice.Items, cancellationToken).AsTask();
        }

        if (slice.Items.Count <= SystemStore.MaxDirectorySummaryBatch)
        {
            var names = new string[slice.Items.Count];
            for (var i = 0; i < slice.Items.Count; i++)
            {
                names[i] = slice.Items[i].Name;
            }

            storageTask = systemStore.BatchDatabaseStorageSummariesAsync(
                projectId,
                slice.Items,
                knownRegions,
                replication,
                cancellationToken).AsTask();
            if (analytics is not null)
            {
                trafficTask = analytics.BatchDatabaseTraffic24hAsync(projectId, names, cancellationToken).AsTask();
            }
        }

        if (storageTask is not null)
        {
            var storageOutcome = await storageTask;
            storageMap = storageOutcome switch
            {
                IReadOnlyDictionary<string, DatabaseStorageSummary> found => found,
                StorageSummarySkipped => null,
            };
        }

        if (trafficTask is not null)
        {
            var trafficOutcome = await trafficTask;
            trafficMap = trafficOutcome switch
            {
                IReadOnlyDictionary<string, DatabaseTrafficSummary> found => found,
                AnalyticsDirectorySkipped => null,
                AnalyticsStorageFailure => null,
            };
        }

        if (tenantTask is not null)
        {
            var tenantOutcome = await tenantTask;
            tenantMap = tenantOutcome switch
            {
                IReadOnlyDictionary<string, TenantDirectorySummary> found => found,
                TenantSummarySkipped => null,
            };
        }

        var entries = new DatabaseDirectoryEntry[slice.Items.Count];
        for (var i = 0; i < slice.Items.Count; i++)
        {
            var db = slice.Items[i];
            var normalized = db.Regions.Count > 0 ? db : db with { Regions = knownRegions };

            long? requests = null;
            long? errors = null;
            long? serverErrors = null;
            if (trafficMap is not null && trafficMap.TryGetValue(db.Name, out var traffic))
            {
                requests = traffic.Requests;
                errors = traffic.Errors;
                serverErrors = traffic.ServerErrors;
            }

            long? storageBytes = null;
            string? tier = null;
            string storageState = DatabaseStorageStates.Unavailable;
            if (storageMap is not null && storageMap.TryGetValue(db.Name, out var storage))
            {
                storageBytes = storage.StorageBytes;
                tier = storage.Tier;
                storageState = storage.StorageState;
            }

            string? tenantDisplayName = null;
            string? tenantType = null;
            if (db.Tenant is { TenantId: { Length: > 0 } tenantId }
                && tenantMap is not null
                && tenantMap.TryGetValue(tenantId, out var tenant))
            {
                tenantDisplayName = tenant.DisplayName;
                tenantType = tenant.Type;
            }

            entries[i] = new DatabaseDirectoryEntry(
                normalized,
                requests,
                errors,
                storageBytes,
                tier,
                tenantDisplayName,
                tenantType,
                storageState,
                serverErrors,
                replication?.RevisionOf(db));
        }

        return Results.Json(new DatabaseDirectoryPage(entries, slice.NextCursor, slice.Total), ServerJson.Options);
    }

    internal static IResult RespondWithRevisions(ServerConfig config, PeerDiscovery discovery, ReplicationCoordinator? replication, DatabaseDirectorySlice slice)
    {
        var knownRegions = DatabaseRegions.KnownRegions(config, discovery);
        var entries = slice.Items.Select(db => new DatabaseDirectoryEntry(
            db.Regions.Count > 0 ? db : db with { Regions = knownRegions },
            Revision: replication?.RevisionOf(db)));
        return Results.Json(new DatabaseDirectoryPage([.. entries], slice.NextCursor, slice.Total), ServerJson.Options);
    }

    private static bool HasTenantDatabases(IReadOnlyList<DatabaseInfo> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Tenant is { TenantId.Length: > 0 })
            {
                return true;
            }
        }

        return false;
    }
}
