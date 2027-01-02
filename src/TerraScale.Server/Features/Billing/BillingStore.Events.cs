using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private const int CompactionBatchSize = 200;
    private const int MaxCompactionBatches = 25;
    private const int EventPruneBatchSize = 250;
    private const int MaxEventPruneBatches = 8;
    private static readonly string[] IdOnlySelect = ["id"];
    private static readonly JsonElement JsonTrue = BuildElement(static writer => writer.WriteBooleanValue(true));

    public async ValueTask<int> CompactBillingEventsAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.IsNull, EventCreatedField, JsonFalse),
                new FilterNode(FilterOperator.Lt, "processed_at", BuildElement(writer => writer.WriteStringValue(olderThan.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture)))),
                new FilterNode(
                    FilterOperator.Or,
                    Children:
                    [
                        new FilterNode(FilterOperator.IsNull, CompactedField),
                        new FilterNode(FilterOperator.Eq, CompactedField, JsonFalse),
                    ]),
            ]);
        var compacted = 0;
        for (var batch = 0; batch < MaxCompactionBatches; batch++)
        {
            var res = await engine.QueryAsync(
                Db,
                BillingEventsCol,
                new QueryRequest(Where: filter, Sort: [new SortSpec("processed_at")], Limit: CompactionBatchSize, IncludeTotal: false),
                cancellationToken);
            var page = res switch
            {
                QueryResponse r => r.Items,
                CollectionNotFound => [],
                EngineValidationFailure => [],
                StorageFailure => [],
            };
            if (page.Count == 0)
            {
                return compacted;
            }

            var operations = page
                .Select(static doc => new TransactionOperation(TransactionOpKind.Update, BillingEventsCol, doc.Id, CompactedPayload))
                .ToArray();
            var committed = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(operations), cancellationToken);
            var applied = committed switch
            {
                TransactionResponse response => response.Results.Count,
                CollectionNotFound => 0,
                DocumentNotFound => 0,
                EngineValidationFailure => 0,
                UniqueConstraintFailure => 0,
                ForeignKeyFailure => 0,
                StorageFailure => 0,
            };
            if (applied == 0)
            {
                return compacted;
            }

            compacted += applied;
            if (page.Count < CompactionBatchSize)
            {
                return compacted;
            }
        }

        return compacted;
    }

    public async ValueTask<int> PruneCompactedBillingEventsAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, CompactedField, JsonTrue),
                new FilterNode(FilterOperator.Lt, "processed_at", BuildElement(writer => writer.WriteStringValue(olderThan.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture)))),
            ]);
        var removed = 0;
        for (var batch = 0; batch < MaxEventPruneBatches; batch++)
        {
            var res = await engine.QueryAsync(
                Db,
                BillingEventsCol,
                new QueryRequest(Where: filter, Sort: [new SortSpec("processed_at")], Select: IdOnlySelect, Limit: EventPruneBatchSize, IncludeTotal: false),
                cancellationToken);
            var page = res switch
            {
                QueryResponse r => r.Items,
                CollectionNotFound => [],
                EngineValidationFailure => [],
                StorageFailure => [],
            };
            if (page.Count == 0)
            {
                return removed;
            }

            var ids = new string[page.Count];
            for (var i = 0; i < page.Count; i++)
            {
                ids[i] = page[i].Id;
            }

            var deleted = await engine.DeleteManyAsync(
                Db,
                BillingEventsCol,
                new BulkDeleteRequest(new FilterNode(FilterOperator.In, "id", StringArray(ids))),
                cancellationToken);
            var affected = deleted switch
            {
                BulkWriteResponse response => response.Affected,
                BulkWriteLimitExceeded or CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => -1,
            };
            if (affected <= 0)
            {
                return removed;
            }

            removed += affected;
            if (page.Count < EventPruneBatchSize)
            {
                return removed;
            }
        }

        return removed;
    }

    private static readonly JsonElement CompactedPayload = BuildObject(static writer =>
    {
        writer.WriteStartObject(EventPayloadField);
        writer.WriteBoolean(CompactedField, true);
        writer.WriteEndObject();
        writer.WriteBoolean(CompactedField, true);
    });
}
