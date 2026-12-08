using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Analytics;

public readonly union RollupExpiryOutcome(int, AnalyticsStorageFailure);

public sealed partial class AnalyticsRollupStore
{
    private const int ExpiryBatch = 200;

    private const int MaxExpiryBatches = 50;

    public async ValueTask<RollupExpiryOutcome> ExpireAsync(string node, long step, long cutoff, CancellationToken cancellationToken)
    {
        var removed = 0;
        for (var batch = 0; batch < MaxExpiryBatches; batch++)
        {
            var listed = await engine.QueryAsync(
                Db,
                RollupsCollection,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.And, Children:
                    [
                        new FilterNode(FilterOperator.Eq, "node_id", Json(node)),
                        new FilterNode(FilterOperator.Eq, "step", Json(step)),
                        new FilterNode(FilterOperator.Lt, "bucket", Json(cutoff)),
                    ]),
                    Limit: ExpiryBatch,
                    IncludeTotal: false),
                cancellationToken);
            var (ids, failure) = listed switch
            {
                QueryResponse response => (response.Items.Select(static item => item.Id).ToArray(), (AnalyticsStorageFailure?)null),
                CollectionNotFound => ([], null),
                EngineValidationFailure v => ([], new AnalyticsStorageFailure(v.Message)),
                StorageFailure s => ((string[])[], new AnalyticsStorageFailure(s.Detail)),
            };
            if (failure is { } readFailure)
            {
                return readFailure;
            }

            if (ids.Length == 0)
            {
                return removed;
            }

            var deleted = await engine.ExecuteTransactionAsync(
                Db,
                new TransactionRequest([.. ids.Select(static id => new TransactionOperation(TransactionOpKind.Delete, RollupsCollection, id))]),
                cancellationToken);
            AnalyticsStorageFailure? deleteFailure = deleted switch
            {
                TransactionResponse => null,
                DocumentNotFound => null,
                CollectionNotFound nf => new AnalyticsStorageFailure($"Collection '{nf.Name}' is missing."),
                EngineValidationFailure v => new AnalyticsStorageFailure(v.Message),
                UniqueConstraintFailure u => new AnalyticsStorageFailure(u.Detail),
                ForeignKeyFailure fk => new AnalyticsStorageFailure(fk.Detail),
                StorageFailure s => new AnalyticsStorageFailure(s.Detail),
            };
            if (deleteFailure is { } writeFailure)
            {
                return writeFailure;
            }

            removed += ids.Length;
            if (ids.Length < ExpiryBatch)
            {
                return removed;
            }
        }

        return removed;
    }

    public async ValueTask<AnalyticsStorageFailure?> ForgetNodeAsync(string node, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(Db, NodesCollection, DocumentNode(node), cancellationToken);
        return deleted switch
        {
            DocumentDeleted => null,
            DocumentNotFound => null,
            CollectionNotFound => null,
            ForeignKeyFailure fk => new AnalyticsStorageFailure(fk.Detail),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
    }
}
