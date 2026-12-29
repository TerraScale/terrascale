using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Management;

public interface IAppCleanupStep
{
    string Name { get; }

    ValueTask<int> DeleteAppAsync(AppKey key, CancellationToken cancellationToken);
}

public interface IAppBlobPinSource
{
    ValueTask<IReadOnlyCollection<string>?> GetPinnedDigestsAsync(
        AppKey key,
        IReadOnlyCollection<string> keptVersions,
        CancellationToken cancellationToken);
}

internal sealed class CollectionAppCleanupStep(
    string name,
    DocumentEngine engine,
    HostingDatabase database,
    string collection,
    string appIdField = "app_id") : IAppCleanupStep
{
    private const int BatchSize = 500;

    public string Name { get; } = name;

    public async ValueTask<int> DeleteAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        var deletedTotal = 0;
        var where = new FilterNode(FilterOperator.Eq, appIdField, JsonSerializer.SerializeToElement(key.Id, HostingJson.Options));
        while (true)
        {
            var query = new QueryRequest(
                Where: where,
                Sort: [new SortSpec("id")],
                Limit: BatchSize,
                IncludeTotal: false);
            var scanned = await engine.QueryAsync(database.DatabaseKey, collection, query, cancellationToken).ConfigureAwait(false);
            if (scanned is not QueryResponse page || page.Items.Count == 0)
            {
                break;
            }

            var ids = new string[page.Items.Count];
            for (var i = 0; i < page.Items.Count; i++)
            {
                ids[i] = page.Items[i].Id;
            }

            var bulkWhere = new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids, HostingJson.Options));
            var removed = await engine.DeleteManyAsync(database.DatabaseKey, collection, new BulkDeleteRequest(bulkWhere), cancellationToken).ConfigureAwait(false);
            switch (removed)
            {
                case BulkWriteResponse response:
                    deletedTotal += response.Affected;
                    if (page.Items.Count < BatchSize)
                    {
                        return deletedTotal;
                    }
                    break;
                case BulkWriteLimitExceeded or EngineValidationFailure or CollectionNotFound or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure:
                    return deletedTotal;
            }
        }

        return deletedTotal;
    }
}

internal sealed class DelegateAppCleanupStep(
    string name,
    Func<AppKey, CancellationToken, ValueTask<int>> action) : IAppCleanupStep
{
    public string Name { get; } = name;

    public ValueTask<int> DeleteAppAsync(AppKey key, CancellationToken cancellationToken) =>
        action(key, cancellationToken);
}
