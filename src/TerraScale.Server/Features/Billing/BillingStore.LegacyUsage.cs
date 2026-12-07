using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private const string LegacyUsageCol = "usage";

    private const string LegacyUsageNode = "legacy";

    private const int LegacyFoldPageSize = 200;

    private async ValueTask FoldLegacyUsageAsync(CancellationToken cancellationToken)
    {
        var after = string.Empty;
        while (true)
        {
            var res = await engine.QueryAsync(
                Db,
                LegacyUsageCol,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.Gt, "id", BuildElement(writer => writer.WriteStringValue(after))),
                    Sort: [new SortSpec("id")],
                    Limit: LegacyFoldPageSize,
                    IncludeTotal: false),
                cancellationToken);
            IReadOnlyList<StoredDocument> page = res switch
            {
                QueryResponse r => r.Items,
                CollectionNotFound => [],
                EngineValidationFailure v => throw new InvalidOperationException($"Legacy usage fold failed: {v.Message}"),
                StorageFailure s => throw new InvalidOperationException($"Legacy usage fold failed: {s.Detail}"),
            };
            foreach (var doc in page)
            {
                await FoldLegacyDocumentAsync(doc, cancellationToken);
            }

            if (page.Count < LegacyFoldPageSize)
            {
                return;
            }

            after = page[^1].Id;
        }
    }

    private async ValueTask FoldLegacyDocumentAsync(StoredDocument legacy, CancellationToken cancellationToken)
    {
        var projectId = RequiredString(legacy.Data, "project_id");
        var period = RequiredString(legacy.Data, "period");
        var count = OptionalLong(legacy.Data, "requests_count") ?? 0L;
        List<TransactionOperation> operations = [new TransactionOperation(TransactionOpKind.Delete, LegacyUsageCol, legacy.Id)];
        if (count > 0)
        {
            operations.Insert(0, new TransactionOperation(
                TransactionOpKind.Upsert,
                UsageRequestsCol,
                RequestsBucketId(projectId, period, LegacyUsageNode),
                BuildObject(writer =>
                {
                    writer.WriteString("project_id", projectId);
                    writer.WriteString("period", period);
                    writer.WriteString("node_id", LegacyUsageNode);
                    writer.WriteNumber("requests_count", count);
                })));
        }

        var committed = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(operations), cancellationToken);
        var failure = committed switch
        {
            TransactionResponse => null,
            DocumentNotFound => null,
            ForeignKeyFailure => await DeleteOrphanedLegacyAsync(legacy.Id, cancellationToken),
            CollectionNotFound nf => Failed(nf).Message,
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is { } message)
        {
            throw new InvalidOperationException($"Legacy usage fold failed for '{legacy.Id}': {message}");
        }
    }

    private async ValueTask<string?> DeleteOrphanedLegacyAsync(string id, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(Db, LegacyUsageCol, id, cancellationToken: cancellationToken);
        return deleted switch
        {
            DocumentDeleted => null,
            DocumentNotFound => null,
            CollectionNotFound => null,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
    }
}
