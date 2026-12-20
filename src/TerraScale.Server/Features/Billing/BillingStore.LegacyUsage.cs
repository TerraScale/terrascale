using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct LegacyUsageFolded(int Folded, string? NextCursor, string? Failure);

public readonly union LegacyUsageFoldOutcome(LegacyUsageFolded, BillingStorageError);

public sealed partial class BillingStore
{
    private const string LegacyUsageCol = "usage";

    private const string LegacyUsageNode = "legacy";

    private const int LegacyFoldPageSize = 100;

    public async ValueTask<LegacyUsageFoldOutcome> FoldLegacyUsagePageAsync(string after, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            LegacyUsageCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Gt, "id", BuildElement(writer => writer.WriteStringValue(after))),
                Sort: SortByIdAsc,
                Limit: LegacyFoldPageSize,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => await FoldLegacyPageAsync(r.Items, cancellationToken),
            CollectionNotFound => LegacyCollectionAbsent(),
            EngineValidationFailure v => new BillingStorageError(v.Message),
            StorageFailure s => Failed(s),
        };
    }

    private LegacyUsageFolded LegacyCollectionAbsent()
    {
        _cache.MarkLegacyUsageAbsent();
        return new LegacyUsageFolded(0, null, null);
    }

    private async ValueTask<LegacyUsageFoldOutcome> FoldLegacyPageAsync(IReadOnlyList<StoredDocument> page, CancellationToken cancellationToken)
    {
        var folded = 0;
        string? failure = null;
        foreach (var doc in page)
        {
            if (await FoldLegacyDocumentAsync(doc, cancellationToken) is { } message)
            {
                failure ??= $"Legacy usage row '{doc.Id}': {message}";
                continue;
            }

            folded++;
        }

        return new LegacyUsageFolded(folded, page.Count < LegacyFoldPageSize ? null : page[^1].Id, failure);
    }

    private async ValueTask<string?> FoldLegacyDocumentAsync(StoredDocument legacy, CancellationToken cancellationToken)
    {
        if (OptionalString(legacy.Data, "project_id") is not { } projectId || OptionalString(legacy.Data, "period") is not { } period)
        {
            return "the row has no project_id or period";
        }

        var count = OptionalLong(legacy.Data, "requests_count") ?? 0L;
        List<TransactionOperation> operations = [new TransactionOperation(TransactionOpKind.Delete, LegacyUsageCol, legacy.Id)];
        if (count > 0)
        {
            if (!PlatformIdentity.IsPlatformProject(projectId))
            {
                var owner = await ResolveProjectOwnerAsync(projectId, cancellationToken);
                if (owner is BillingStorageError error)
                {
                    return error.Message;
                }
                if (owner is ProjectOwner found)
                {
                    operations.Add(AccountMeter(found.OwnerId, period, LegacyUsageNode, RequestsBucketId(projectId, period, LegacyUsageNode), count));
                }
            }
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
        return committed switch
        {
            TransactionResponse => null,
            DocumentNotFound => null,
            ForeignKeyFailure => await DeleteOrphanedLegacyAsync(legacy.Id, cancellationToken),
            CollectionNotFound nf => Failed(nf).Message,
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            StorageFailure s => s.Detail,
        };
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
