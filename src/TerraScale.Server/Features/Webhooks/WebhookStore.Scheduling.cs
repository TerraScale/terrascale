using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookStore
{
    public const int MaxDeliveriesPerTransaction = DocumentEngine.MaxTransactionOperations;

    public const int MaxDeliveriesPerInsert = 32;

    public const int MaxDeliveryBytesPerInsert = 512 * 1024;

    public static readonly IReadOnlyList<string> OpenStatuses = [WebhookDeliveryStatus.Pending, WebhookDeliveryStatus.Retrying];

    public async ValueTask<WebhookInsertOutcome> InsertDeliveriesAsync(IReadOnlyList<NewWebhookDelivery> deliveries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deliveries);
        var total = new WebhookDeliveriesInserted(0, 0, null);
        List<WebhookDeliveryRecord>? created = null;
        foreach (var chunk in InsertChunks(deliveries))
        {
            var committed = await engine.ExecuteTransactionAsync(
                SystemStore.SystemDb,
                new TransactionRequest([.. chunk.Select(static delivery => new TransactionOperation(TransactionOpKind.Create, DeliveriesCollection, delivery.Id, DeliveryJson(delivery)))]),
                cancellationToken);
            var outcome = committed switch
            {
                TransactionResponse response => CreatedDeliveries(response),
                UniqueConstraintFailure => await InsertMissingAsync(chunk, cancellationToken),
                ForeignKeyFailure => await InsertEachAsync(chunk, cancellationToken),
                DocumentNotFound => await InsertEachAsync(chunk, cancellationToken),
                EngineValidationFailure => await InsertEachAsync(chunk, cancellationToken),
                CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
                StorageFailure s => (WebhookInsertOutcome)new WebhookStorageFailure(s.Detail),
            };
            var failed = outcome switch
            {
                WebhookDeliveriesInserted inserted => Accumulate(ref total, ref created, inserted),
                WebhookStorageFailure storageFailure => storageFailure,
            };
            if (failed is { } failure)
            {
                return failure;
            }
        }

        return created is { Count: > 0 } ? total with { Records = created } : total;
    }

    private static IEnumerable<NewWebhookDelivery[]> InsertChunks(IReadOnlyList<NewWebhookDelivery> deliveries)
    {
        var chunk = new List<NewWebhookDelivery>(MaxDeliveriesPerInsert);
        var bytes = 0;
        foreach (var delivery in deliveries)
        {
            var size = Encoding.UTF8.GetByteCount(delivery.Payload);
            if (chunk.Count > 0 && (chunk.Count >= MaxDeliveriesPerInsert || bytes + size > MaxDeliveryBytesPerInsert))
            {
                yield return [.. chunk];
                chunk.Clear();
                bytes = 0;
            }

            chunk.Add(delivery);
            bytes += size;
        }

        if (chunk.Count > 0)
        {
            yield return [.. chunk];
        }
    }

    private static WebhookStorageFailure? Accumulate(ref WebhookDeliveriesInserted total, ref List<WebhookDeliveryRecord>? created, WebhookDeliveriesInserted inserted)
    {
        total = new WebhookDeliveriesInserted(total.Inserted + inserted.Inserted, total.Rejected + inserted.Rejected, total.Rejection ?? inserted.Rejection);
        if (inserted.Records is { Count: > 0 } records)
        {
            created ??= new List<WebhookDeliveryRecord>(records.Count);
            created.AddRange(records);
        }

        return null;
    }

    private static WebhookDeliveriesInserted CreatedDeliveries(TransactionResponse response)
    {
        var records = new List<WebhookDeliveryRecord>(response.Results.Count);
        for (var i = 0; i < response.Results.Count; i++)
        {
            if (response.Results[i].Document is { } document)
            {
                records.Add(ToDelivery(document));
            }
        }

        return new WebhookDeliveriesInserted(response.Results.Count, 0, null) { Records = records };
    }

    public async ValueTask<WebhookDueDeliveriesOutcome> ListOpenForHookAsync(
        WebhookHookRef hook,
        string originNode,
        int limit,
        DateTimeOffset? dueAfter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var take = Math.Max(1, limit);
        List<FilterNode> clauses = [Eq("webhook_id", hook.WebhookId), Eq("origin_node", originNode)];
        if (dueAfter is { } after)
        {
            clauses.Add(new FilterNode(FilterOperator.Gt, "next_attempt_at", SystemDocuments.ToElement(FormatTimestamp(after))));
        }

        var open = new List<WebhookDueDelivery>(take * OpenStatuses.Count);
        for (var i = 0; i < OpenStatuses.Count; i++)
        {
            var status = OpenStatuses[i];
            var listed = await engine.QueryAsync(
                SystemStore.SystemDb,
                DeliveriesCollection,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.And, Children: [.. clauses, Eq("status", status)]),
                    Sort: [new SortSpec("next_attempt_at")],
                    Limit: take,
                    IncludeTotal: false),
                cancellationToken);
            var failure = listed switch
            {
                QueryResponse response => CollectOpen(open, response.Items, hook),
                CollectionNotFound => null,
                EngineValidationFailure v => v.Message,
                StorageFailure s => s.Detail,
            };
            if (failure is not null)
            {
                return new WebhookStorageFailure(failure);
            }

            if (open.Count >= take)
            {
                break;
            }
        }

        if (open.Count <= 1)
        {
            return open.ToArray();
        }

        return open
            .OrderBy(static delivery => delivery.NextAttemptAt ?? DateTimeOffset.MinValue)
            .ThenBy(static delivery => delivery.Id, StringComparer.Ordinal)
            .Take(take)
            .ToArray();
    }

    public async ValueTask<WebhookDueDeliveriesOutcome> ListOpenHooksAsync(
        string originNode,
        string status,
        string? afterWebhookId,
        int limit,
        CancellationToken cancellationToken)
    {
        var hooks = new List<WebhookDueDelivery>(Math.Max(1, limit));
        var after = afterWebhookId;
        while (hooks.Count < Math.Max(1, limit))
        {
            var listed = await engine.QueryAsync(
                SystemStore.SystemDb,
                DeliveriesCollection,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.And, Children:
                    [
                        Eq("origin_node", originNode),
                        Eq("status", status),
                        .. after is null ? Array.Empty<FilterNode>() : [new FilterNode(FilterOperator.Gt, "webhook_id", SystemDocuments.ToElement(after))],
                    ]),
                    Sort: [new SortSpec("webhook_id"), new SortSpec("next_attempt_at")],
                    Select: ["id", "webhook_id", "project_id", "next_attempt_at"],
                    Limit: 1,
                    IncludeTotal: false),
                cancellationToken);
            (WebhookStorageFailure? Failure, WebhookDueDelivery? Hook) step = listed switch
            {
                QueryResponse response => (null, response.Items.Count > 0 ? ToOpenHook(response.Items[0]) : null),
                CollectionNotFound => (null, null),
                EngineValidationFailure v => (new WebhookStorageFailure(v.Message), null),
                StorageFailure s => (new WebhookStorageFailure(s.Detail), null),
            };
            if (step.Failure is { } failure)
            {
                return failure;
            }

            if (step.Hook is not { } hook)
            {
                break;
            }

            hooks.Add(hook);
            after = hook.WebhookId;
        }

        return hooks.ToArray();
    }

    private static WebhookDueDelivery ToOpenHook(StoredDocument document) => new(
        document.Id,
        SystemDocuments.ReadRequiredString(document, "webhook_id"),
        SystemDocuments.ReadRequiredString(document, "project_id"),
        SystemDocuments.ReadTimestamp(document, "next_attempt_at"));

    private static string? CollectOpen(List<WebhookDueDelivery> open, IReadOnlyList<StoredDocument> documents, WebhookHookRef hook)
    {
        foreach (var document in documents)
        {
            var record = ToDelivery(document);
            open.Add(new WebhookDueDelivery(record.Id, hook.WebhookId, hook.ProjectId, record.NextAttemptAt) { Record = record });
        }

        return null;
    }

    public async ValueTask<WebhookOriginsOutcome> ListOpenOriginsAsync(DateTimeOffset dueBefore, CancellationToken cancellationToken)
    {
        var aggregated = await engine.AggregateAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new AggregateRequest(DueFilter(null, dueBefore), ["origin_node"], [new AggregateMetric("due", AggregateFunction.Count)]),
            cancellationToken);
        return aggregated switch
        {
            AggregateResponse response => response.Rows.Select(static row => ReadRowString(row, "origin_node")).Where(static origin => origin.Length > 0).ToArray(),
            CollectionNotFound => Array.Empty<string>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookBatchOutcome> AdoptDeliveriesAsync(string fromOrigin, string toOrigin, DateTimeOffset dueBefore, CancellationToken cancellationToken)
    {
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(Where: DueFilter(fromOrigin, dueBefore), Select: ["id"], Limit: MaxDeliveriesPerTransaction, IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse { Items.Count: 0 } => 0,
            QueryResponse response => await ReassignAsync([.. response.Items.Select(static item => item.Id)], toOrigin, cancellationToken),
            CollectionNotFound => 0,
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDueDeliveriesOutcome> ListUnstampedAsync(string originNode, int limit, CancellationToken cancellationToken)
    {
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children:
                [
                    Eq("origin_node", originNode),
                    new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(
                        new[] { WebhookDeliveryStatus.Pending, WebhookDeliveryStatus.Retrying },
                        ServerJson.Options)),
                    new FilterNode(FilterOperator.Or, Children:
                    [
                        new FilterNode(FilterOperator.IsNull, "lease_owner"),
                        new FilterNode(FilterOperator.Lt, "lease_until", SystemDocuments.ToElement(FormatTimestamp(OwnerLeaseUntil))),
                    ]),
                ]),
                Select: ["id", "webhook_id", "project_id", "next_attempt_at"],
                Limit: Math.Clamp(limit, 1, MaxDeliveriesPerTransaction),
                IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => response.Items.Select(ToOpenHook).ToArray(),
            CollectionNotFound => Array.Empty<WebhookDueDelivery>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public ValueTask<WebhookBatchOutcome> StampAsync(IReadOnlyList<string> deliveryIds, string owner, CancellationToken cancellationToken) =>
        ReassignAsync(deliveryIds, owner, cancellationToken);

    private async ValueTask<WebhookBatchOutcome> ReassignAsync(IReadOnlyList<string> deliveryIds, string toOrigin, CancellationToken cancellationToken)
    {
        if (deliveryIds.Count == 0)
        {
            return 0;
        }

        var change = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["origin_node"] = toOrigin,
            ["lease_owner"] = toOrigin,
            ["lease_until"] = FormatTimestamp(OwnerLeaseUntil),
        });
        var committed = await engine.ExecuteTransactionAsync(
            SystemStore.SystemDb,
            new TransactionRequest([.. deliveryIds.Select(id => new TransactionOperation(TransactionOpKind.Update, DeliveriesCollection, id, change))]),
            cancellationToken);
        return committed switch
        {
            TransactionResponse response => response.Results.Count,
            DocumentNotFound => 0,
            CollectionNotFound => 0,
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookInsertOutcome> InsertMissingAsync(NewWebhookDelivery[] deliveries, CancellationToken cancellationToken)
    {
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(deliveries.Select(static delivery => delivery.Id).ToArray(), ServerJson.Options)),
                Select: ["id"],
                Limit: deliveries.Length,
                IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => await InsertAbsentAsync(deliveries, response.Items.Select(static document => document.Id).ToHashSet(StringComparer.Ordinal), cancellationToken),
            CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            EngineValidationFailure => await InsertEachAsync(deliveries, cancellationToken),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookInsertOutcome> InsertAbsentAsync(IReadOnlyList<NewWebhookDelivery> deliveries, HashSet<string> existing, CancellationToken cancellationToken)
    {
        NewWebhookDelivery[] absent = [.. deliveries.Where(delivery => !existing.Contains(delivery.Id))];
        if (absent.Length == 0)
        {
            return new WebhookDeliveriesInserted(0, 0, null);
        }

        var committed = await engine.ExecuteTransactionAsync(
            SystemStore.SystemDb,
            new TransactionRequest([.. absent.Select(static delivery => new TransactionOperation(TransactionOpKind.Create, DeliveriesCollection, delivery.Id, DeliveryJson(delivery)))]),
            cancellationToken);
        return committed switch
        {
            TransactionResponse response => CreatedDeliveries(response),
            UniqueConstraintFailure => await InsertEachAsync(absent, cancellationToken),
            ForeignKeyFailure => await InsertEachAsync(absent, cancellationToken),
            DocumentNotFound => await InsertEachAsync(absent, cancellationToken),
            EngineValidationFailure => await InsertEachAsync(absent, cancellationToken),
            CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookInsertOutcome> InsertEachAsync(IReadOnlyList<NewWebhookDelivery> deliveries, CancellationToken cancellationToken)
    {
        var inserted = 0;
        var rejected = 0;
        string? rejection = null;
        List<WebhookDeliveryRecord>? records = null;
        foreach (var delivery in deliveries)
        {
            var created = await engine.InsertDocumentAsync(SystemStore.SystemDb, DeliveriesCollection, DeliveryJson(delivery), delivery.Id, cancellationToken);
            var failed = created switch
            {
                StoredDocument document => Count(ref inserted, ref records, document),
                UniqueConstraintFailure => null,
                ForeignKeyFailure => null,
                DocumentNotFound => null,
                EngineValidationFailure v => Reject(ref rejected, ref rejection, $"Delivery {delivery.Id} ({delivery.EventType}) rejected: {v.Message}"),
                CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
                StorageFailure s => (WebhookStorageFailure?)new WebhookStorageFailure(s.Detail),
            };
            if (failed is { } failure)
            {
                return failure;
            }
        }

        return new WebhookDeliveriesInserted(inserted, rejected, rejection) { Records = records };
    }

    private static WebhookStorageFailure? Count(ref int counter, ref List<WebhookDeliveryRecord>? records, StoredDocument document)
    {
        counter++;
        (records ??= []).Add(ToDelivery(document));
        return null;
    }

    private static WebhookStorageFailure? Reject(ref int rejected, ref string? rejection, string reason)
    {
        rejected++;
        rejection ??= reason;
        return null;
    }

    private static FilterNode DueFilter(string? originNode, DateTimeOffset dueBy)
    {
        List<FilterNode> clauses =
        [
            new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(
                new[] { WebhookDeliveryStatus.Pending, WebhookDeliveryStatus.Retrying },
                ServerJson.Options)),
            new FilterNode(FilterOperator.Lte, "next_attempt_at", SystemDocuments.ToElement(FormatTimestamp(dueBy))),
        ];
        if (originNode is { } origin)
        {
            clauses.Insert(0, Eq("origin_node", origin));
        }

        return new FilterNode(FilterOperator.And, Children: clauses);
    }

    private static string ReadRowString(IReadOnlyDictionary<string, JsonElement> row, string name) =>
        row.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : string.Empty;
}
