using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Billing;

public readonly record struct StorageBreakdownBytes(long ObjectBytes, long DatabaseBytes, long BackupBytes)
{
    public long Total => ObjectBytes + DatabaseBytes + BackupBytes;
}

public sealed partial class BillingStore
{
    private readonly SingleFlightCache<StorageSumOutcome> _ownerDatabaseStorageCache = new(
        timeProvider,
        RequestQuotaCacheTtl,
        MaxCachedQuotaEntries,
        static outcome => outcome is StorageBreakdownBytes);

    private readonly union StorageSumOutcome(StorageBreakdownBytes, BillingStorageError);

    private readonly union GroupedTotalsOutcome(Dictionary<string, long>, BillingStorageError);

    private async ValueTask<StorageSumOutcome> SumOwnerStorageBreakdownAsync(string ownerId, CancellationToken cancellationToken)
    {
        var projects = await ListAllIdsAsync(ProjectsCol, CustomerProjectsOwnedBy(ownerId), [], cancellationToken);
        if (projects is not string[] projectIds)
        {
            return projects is BillingStorageError listFailure ? listFailure : new StorageBreakdownBytes(0, 0, 0);
        }

        var objects = await storageMeter.MeasureObjectsAsync(projectIds, cancellationToken);
        if (objects is not IReadOnlyDictionary<string, ProjectFileStats> files)
        {
            return objects is BillingStorageError objectFailure ? objectFailure : new StorageBreakdownBytes(0, 0, 0);
        }

        var databases = await _ownerDatabaseStorageCache.GetAsync(
            ownerId,
            () => SumDatabaseStorageAsync(projectIds),
            cancellationToken);
        return databases switch
        {
            StorageBreakdownBytes measured => measured with { ObjectBytes = files.Values.Sum(static item => item.TotalBytes) },
            BillingStorageError s => s,
        };
    }

    private async ValueTask<StorageSumOutcome> SumDatabaseStorageAsync(string[] projectIds)
    {
        var measured = await storageMeter.MeasureDatabasesAsync(projectIds, CancellationToken.None);
        return measured switch
        {
            IReadOnlyDictionary<string, DatabaseStorage> databases => new StorageBreakdownBytes(
                0,
                databases.Values.Sum(static item => item.DatabaseBytes),
                databases.Values.Sum(static item => item.BackupBytes)),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<GroupedTotalsOutcome> SumByProjectAsync(
        string collection,
        string[] projectIds,
        Func<FilterNode, FilterNode> filterFor,
        AggregateMetric metric,
        CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var request = new AggregateRequest(
                Where: filterFor(new FilterNode(FilterOperator.In, "project_id", StringArray(chunk))),
                GroupBy: ["project_id"],
                Metrics: [metric]);
            var res = await engine.AggregateAsync(Db, collection, request, cancellationToken);
            var failure = res switch
            {
                AggregateResponse r => Collect(totals, r, metric.As),
                CollectionNotFound => null,
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return totals;
    }

    private static BillingStorageError? Collect(Dictionary<string, long> totals, AggregateResponse response, string metric)
    {
        foreach (var row in response.Rows)
        {
            if (row.TryGetValue("project_id", out var project) && project.ValueKind == JsonValueKind.String && project.GetString() is { } projectId
                && OptionalLong(row, metric) is { } total)
            {
                totals[projectId] = total;
            }
        }

        return null;
    }

    private async ValueTask<CountOutcome> SumFieldAsync(string collection, FilterNode filter, string field, CancellationToken cancellationToken)
    {
        var request = new AggregateRequest(Where: filter, Metrics: [new AggregateMetric("total", AggregateFunction.Sum, field)]);
        var res = await engine.AggregateAsync(Db, collection, request, cancellationToken);
        return res switch
        {
            AggregateResponse r => AggregateLong(r, "total"),
            CollectionNotFound => 0L,
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static long? OptionalLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : null;
}
