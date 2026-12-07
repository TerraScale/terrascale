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

    public const int MaxDueRowsScanned = 256;

    public const int MaxDuePagesScanned = 32;

    public const int MaxDueHooksScanned = TerraScale.Engine.Storage.QueryLimits.MaxInValues;

    private const string NextAttemptMetric = "next";

    public async ValueTask<WebhookInsertOutcome> InsertDeliveriesAsync(IReadOnlyList<NewWebhookDelivery> deliveries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deliveries);
        var total = new WebhookDeliveriesInserted(0, 0, null);
        foreach (var chunk in InsertChunks(deliveries))
        {
            var committed = await engine.ExecuteTransactionAsync(
                SystemStore.SystemDb,
                new TransactionRequest([.. chunk.Select(static delivery => new TransactionOperation(TransactionOpKind.Create, DeliveriesCollection, delivery.Id, DeliveryJson(delivery)))]),
                cancellationToken);
            var outcome = committed switch
            {
                TransactionResponse response => new WebhookDeliveriesInserted(response.Results.Count, 0, null),
                UniqueConstraintFailure => await InsertMissingAsync(chunk, cancellationToken),
                ForeignKeyFailure => await InsertEachAsync(chunk, cancellationToken),
                DocumentNotFound => await InsertEachAsync(chunk, cancellationToken),
                EngineValidationFailure => await InsertEachAsync(chunk, cancellationToken),
                CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
                StorageFailure s => (WebhookInsertOutcome)new WebhookStorageFailure(s.Detail),
            };
            var failed = outcome switch
            {
                WebhookDeliveriesInserted inserted => Accumulate(ref total, inserted),
                WebhookStorageFailure storageFailure => storageFailure,
            };
            if (failed is { } failure)
            {
                return failure;
            }
        }

        return total;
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

    private static WebhookStorageFailure? Accumulate(ref WebhookDeliveriesInserted total, WebhookDeliveriesInserted inserted)
    {
        total = new WebhookDeliveriesInserted(total.Inserted + inserted.Inserted, total.Rejected + inserted.Rejected, total.Rejection ?? inserted.Rejection);
        return null;
    }

    public async ValueTask<WebhookDueHooksOutcome> ListDueHooksAsync(string originNode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var aggregated = await engine.AggregateAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new AggregateRequest(
                DueFilter(originNode, now, null),
                ["webhook_id", "project_id"],
                [new AggregateMetric(NextAttemptMetric, AggregateFunction.Min, "next_attempt_at")]),
            cancellationToken);
        return aggregated switch
        {
            AggregateResponse response => OrderDueHooks(response.Rows.Select(static row => new WebhookDueHook(
                ReadRowString(row, "webhook_id"),
                ReadRowString(row, "project_id"),
                ReadRowTimestamp(row, NextAttemptMetric)))),
            CollectionNotFound => Array.Empty<WebhookDueHook>(),
            EngineValidationFailure => await ListDueHooksFromRowsAsync(originNode, now, cancellationToken),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDueDeliveriesOutcome> ListDueForHookAsync(
        WebhookDueHook hook,
        string originNode,
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(
                Where: DueFilter(originNode, now, hook.WebhookId),
                Sort: [new SortSpec("next_attempt_at")],
                Select: ["id"],
                Limit: Math.Max(1, limit),
                IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => response.Items.Select(document => new WebhookDueDelivery(document.Id, hook.WebhookId, hook.ProjectId)).ToArray(),
            CollectionNotFound => Array.Empty<WebhookDueDelivery>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookOriginsOutcome> ListOpenOriginsAsync(DateTimeOffset dueBefore, CancellationToken cancellationToken)
    {
        var aggregated = await engine.AggregateAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new AggregateRequest(DueFilter(null, dueBefore, null), ["origin_node"], [new AggregateMetric("due", AggregateFunction.Count)]),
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
            new QueryRequest(Where: DueFilter(fromOrigin, dueBefore, null), Select: ["id"], Limit: MaxDeliveriesPerTransaction, IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse { Items.Count: 0 } => 0,
            QueryResponse response => await ReassignAsync(response.Items, toOrigin, cancellationToken),
            CollectionNotFound => 0,
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookBatchOutcome> StampOwnerLeasesAsync(string originNode, CancellationToken cancellationToken)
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
                Select: ["id"],
                Limit: MaxDeliveriesPerTransaction,
                IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse { Items.Count: 0 } => 0,
            QueryResponse response => await ReassignAsync(response.Items, originNode, cancellationToken),
            CollectionNotFound => 0,
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookBatchOutcome> ReassignAsync(IReadOnlyList<StoredDocument> documents, string toOrigin, CancellationToken cancellationToken)
    {
        var change = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["origin_node"] = toOrigin,
            ["lease_owner"] = toOrigin,
            ["lease_until"] = FormatTimestamp(OwnerLeaseUntil),
        });
        var committed = await engine.ExecuteTransactionAsync(
            SystemStore.SystemDb,
            new TransactionRequest([.. documents.Select(document => new TransactionOperation(TransactionOpKind.Update, DeliveriesCollection, document.Id, change))]),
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
            TransactionResponse response => new WebhookDeliveriesInserted(response.Results.Count, 0, null),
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
        foreach (var delivery in deliveries)
        {
            var created = await engine.InsertDocumentAsync(SystemStore.SystemDb, DeliveriesCollection, DeliveryJson(delivery), delivery.Id, cancellationToken);
            var failed = created switch
            {
                StoredDocument => Count(ref inserted),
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

        return new WebhookDeliveriesInserted(inserted, rejected, rejection);
    }

    private static WebhookStorageFailure? Count(ref int counter)
    {
        counter++;
        return null;
    }

    private static WebhookStorageFailure? Reject(ref int rejected, ref string? rejection, string reason)
    {
        rejected++;
        rejection ??= reason;
        return null;
    }

    private async ValueTask<WebhookDueHooksOutcome> ListDueHooksFromRowsAsync(string originNode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, WebhookDueHook>(StringComparer.Ordinal);
        for (var page = 0; page < MaxDuePagesScanned && found.Count < MaxDueHooksScanned; page++)
        {
            var where = DueFilter(originNode, now, null);
            if (found.Count > 0)
            {
                where = new FilterNode(FilterOperator.And, Children:
                [
                    where,
                    new FilterNode(FilterOperator.NotIn, "webhook_id", JsonSerializer.SerializeToElement(found.Keys.ToArray(), ServerJson.Options)),
                ]);
            }

            var listed = await engine.QueryAsync(
                SystemStore.SystemDb,
                DeliveriesCollection,
                new QueryRequest(
                    Where: where,
                    Sort: [new SortSpec("next_attempt_at")],
                    Select: ["id", "webhook_id", "project_id", "next_attempt_at"],
                    Limit: MaxDueRowsScanned,
                    IncludeTotal: false),
                cancellationToken);
            var failure = listed switch
            {
                QueryResponse => null,
                CollectionNotFound => null,
                EngineValidationFailure v => v.Message,
                StorageFailure s => (string?)s.Detail,
            };
            if (failure is not null)
            {
                return new WebhookStorageFailure(failure);
            }

            var rows = listed switch
            {
                QueryResponse response => response.Items,
                CollectionNotFound => [],
                EngineValidationFailure => [],
                StorageFailure => (IReadOnlyList<StoredDocument>)[],
            };

            foreach (var document in rows)
            {
                var hook = new WebhookDueHook(
                    SystemDocuments.ReadRequiredString(document, "webhook_id"),
                    SystemDocuments.ReadRequiredString(document, "project_id"),
                    SystemDocuments.ReadTimestamp(document, "next_attempt_at") ?? document.CreatedAt);
                if (hook.WebhookId.Length > 0 && found.Count < MaxDueHooksScanned)
                {
                    found.TryAdd(hook.WebhookId, hook);
                }
            }

            if (rows.Count < MaxDueRowsScanned)
            {
                break;
            }
        }

        return OrderDueHooks(found.Values);
    }

    private static WebhookDueHook[] OrderDueHooks(IEnumerable<WebhookDueHook> hooks) =>
        [.. hooks.Where(static hook => hook.WebhookId.Length > 0 && hook.ProjectId.Length > 0).OrderBy(static hook => hook.NextAttemptAt)];

    private static FilterNode DueFilter(string? originNode, DateTimeOffset dueBy, string? webhookId)
    {
        List<FilterNode> clauses =
        [
            new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(
                new[] { WebhookDeliveryStatus.Pending, WebhookDeliveryStatus.Retrying },
                ServerJson.Options)),
            new FilterNode(FilterOperator.Lte, "next_attempt_at", SystemDocuments.ToElement(FormatTimestamp(dueBy))),
        ];
        if (webhookId is not null)
        {
            clauses.Insert(0, Eq("webhook_id", webhookId));
        }

        if (originNode is { } origin)
        {
            clauses.Insert(0, Eq("origin_node", origin));
        }

        return new FilterNode(FilterOperator.And, Children: clauses);
    }

    private static string ReadRowString(IReadOnlyDictionary<string, JsonElement> row, string name) =>
        row.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : string.Empty;

    private static DateTimeOffset ReadRowTimestamp(IReadOnlyDictionary<string, JsonElement> row, string name) =>
        row.TryGetValue(name, out var element)
        && element.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(element.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;
}
