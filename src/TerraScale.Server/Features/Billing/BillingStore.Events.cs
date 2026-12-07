using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private const int CompactionBatchSize = 200;
    private const int MaxCompactionBatches = 25;

    public async ValueTask<int> CompactBillingEventsAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
    {
        await IndexStoredEventsAsync(MaxCompactionBatches, cancellationToken);
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.IsNull, EventCreatedField, BuildElement(static writer => writer.WriteBooleanValue(false))),
                new FilterNode(FilterOperator.Lt, "processed_at", BuildElement(writer => writer.WriteStringValue(olderThan.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture)))),
                new FilterNode(
                    FilterOperator.Or,
                    Children:
                    [
                        new FilterNode(FilterOperator.IsNull, CompactedField),
                        new FilterNode(FilterOperator.Eq, CompactedField, BuildElement(static writer => writer.WriteBooleanValue(false))),
                    ]),
            ]);
        var compacted = 0;
        for (var batch = 0; batch < MaxCompactionBatches; batch++)
        {
            var res = await engine.QueryAsync(
                Db,
                BillingEventsCol,
                new QueryRequest(Where: filter, Sort: [new SortSpec("processed_at")], Limit: CompactionBatchSize),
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

    private static readonly JsonElement CompactedPayload = BuildObject(static writer =>
    {
        writer.WriteStartObject(EventPayloadField);
        writer.WriteBoolean(CompactedField, true);
        writer.WriteEndObject();
        writer.WriteBoolean(CompactedField, true);
    });
}
