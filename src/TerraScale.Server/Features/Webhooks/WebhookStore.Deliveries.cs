using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookStore
{
    public const int MaxDeliveriesListed = 100;

    public async ValueTask<WebhookDeliveryOutcome> InsertDeliveryAsync(NewWebhookDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var values = new Dictionary<string, object?>
        {
            ["webhook_id"] = delivery.WebhookId,
            ["project_id"] = delivery.ProjectId,
            ["origin_node"] = delivery.OriginNode,
            ["event_id"] = delivery.EventId,
            ["event_type"] = delivery.EventType,
            ["payload"] = delivery.Payload,
            ["status"] = WebhookDeliveryStatus.Pending,
            ["attempt_count"] = 0,
            ["max_attempts"] = delivery.MaxAttempts,
            ["next_attempt_at"] = FormatTimestamp(delivery.NextAttemptAt),
        };
        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            SystemDocuments.BuildJson(values),
            delivery.Id,
            cancellationToken);
        return inserted switch
        {
            StoredDocument document => ToDelivery(document),
            CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new WebhookStorageFailure($"Delivery '{dnf.Id}' vanished during insert."),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure => new WebhookNotFound($"Webhook '{delivery.WebhookId}' not found."),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveryOutcome> GetDeliveryAsync(string deliveryId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(deliveryId))
        {
            return new WebhookNotFound($"Delivery '{deliveryId}' not found.");
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, DeliveriesCollection, deliveryId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => ToDelivery(document),
            DocumentNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            EngineValidationFailure => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveriesOutcome> ListDueDeliveriesAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(
                    new[] { WebhookDeliveryStatus.Pending, WebhookDeliveryStatus.Retrying },
                    ServerJson.Options)),
                new FilterNode(FilterOperator.Lte, "next_attempt_at", SystemDocuments.ToElement(FormatTimestamp(now))),
            ]);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(Where: filter, Sort: [new SortSpec("next_attempt_at")], Limit: limit),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => response.Items.Select(ToDelivery).ToArray(),
            CollectionNotFound => Array.Empty<WebhookDeliveryRecord>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveriesOutcome> ListWebhookDeliveriesAsync(string webhookId, int limit, string? before, CancellationToken cancellationToken)
    {
        var where = before is { Length: > 0 } cursor
            ? new FilterNode(FilterOperator.And, Children: [Eq("webhook_id", webhookId), new FilterNode(FilterOperator.Lt, "id", SystemDocuments.ToElement(cursor))])
            : Eq("webhook_id", webhookId);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(
                Where: where,
                Sort: [new SortSpec("id", SortDirection.Desc)],
                Limit: Math.Clamp(limit, 1, MaxDeliveriesListed)),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => response.Items.Select(ToDelivery).ToArray(),
            CollectionNotFound => Array.Empty<WebhookDeliveryRecord>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookPruneOutcome> PruneDeliveriesAsync(DateTimeOffset cutoff, int limit, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(
                    new[] { WebhookDeliveryStatus.Delivered, WebhookDeliveryStatus.Failed },
                    ServerJson.Options)),
                new FilterNode(FilterOperator.Lt, "updatedAt", SystemDocuments.ToElement(FormatTimestamp(cutoff))),
            ]);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(Where: filter, Select: ["id"], Limit: Math.Max(1, limit)),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => await DeleteDeliveriesAsync(response.Items, cancellationToken),
            CollectionNotFound => 0,
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveryOutcome> RecordAttemptAsync(
        string deliveryId,
        DateTimeOffset expectedUpdatedAt,
        WebhookAttemptUpdate update,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        var values = new Dictionary<string, object?>
        {
            ["status"] = update.Status,
            ["attempt_count"] = update.AttemptCount,
            ["last_status_code"] = update.LastStatusCode,
            ["last_error"] = update.LastError,
            ["last_duration_ms"] = update.DurationMs,
            ["next_attempt_at"] = update.NextAttemptAt is { } next ? FormatTimestamp(next) : null,
            ["delivered_at"] = update.DeliveredAt is { } delivered ? FormatTimestamp(delivered) : null,
            ["lease_owner"] = null,
            ["lease_until"] = null,
        };
        return await UpdateDeliveryAsync(deliveryId, expectedUpdatedAt, values, cancellationToken);
    }

    public ValueTask<WebhookDeliveryOutcome> ClaimDeliveryAsync(
        string deliveryId,
        string owner,
        DateTimeOffset leaseUntil,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken cancellationToken) =>
        UpdateDeliveryAsync(
            deliveryId,
            expectedUpdatedAt,
            new Dictionary<string, object?>
            {
                ["lease_owner"] = owner,
                ["lease_until"] = FormatTimestamp(leaseUntil),
            },
            cancellationToken);

    private async ValueTask<WebhookDeliveryOutcome> UpdateDeliveryAsync(
        string deliveryId,
        DateTimeOffset expectedUpdatedAt,
        Dictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentConditionalAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            deliveryId,
            SystemDocuments.BuildJson(values),
            partial: true,
            FormatTimestamp(expectedUpdatedAt),
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument document => ToDelivery(document),
            PreconditionFailed => new WebhookLeaseLost(deliveryId),
            DocumentNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookPruneOutcome> DeleteDeliveriesAsync(IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var document in documents)
        {
            var removed = await engine.DeleteDocumentAsync(SystemStore.SystemDb, DeliveriesCollection, document.Id, cancellationToken);
            var failure = removed switch
            {
                DocumentDeleted => null,
                DocumentNotFound => null,
                CollectionNotFound => null,
                ForeignKeyFailure fk => (WebhookStorageFailure?)new WebhookStorageFailure(fk.Detail),
                StorageFailure s => new WebhookStorageFailure(s.Detail),
            };
            if (failure is { } failed)
            {
                return failed;
            }

            deleted += removed switch
            {
                DocumentDeleted => 1,
                DocumentNotFound => 0,
                CollectionNotFound => 0,
                ForeignKeyFailure => 0,
                StorageFailure => 0,
            };
        }

        return deleted;
    }

    private static WebhookDeliveryRecord ToDelivery(StoredDocument document) => new(
        document.Id,
        SystemDocuments.ReadRequiredString(document, "webhook_id"),
        SystemDocuments.ReadRequiredString(document, "project_id"),
        SystemDocuments.ReadRequiredString(document, "origin_node"),
        SystemDocuments.ReadRequiredString(document, "event_id"),
        SystemDocuments.ReadRequiredString(document, "event_type"),
        SystemDocuments.ReadRequiredString(document, "payload"),
        SystemDocuments.ReadRequiredString(document, "status"),
        (int)SystemDocuments.ReadLong(document, "attempt_count"),
        (int)SystemDocuments.ReadLong(document, "max_attempts"),
        ReadNullableLong(document, "last_status_code") is { } code ? (int)code : null,
        SystemDocuments.ReadString(document, "last_error"),
        ReadNullableLong(document, "last_duration_ms"),
        SystemDocuments.ReadTimestamp(document, "next_attempt_at"),
        SystemDocuments.ReadTimestamp(document, "delivered_at"),
        document.CreatedAt)
    {
        LeaseOwner = SystemDocuments.ReadString(document, "lease_owner"),
        LeaseUntil = SystemDocuments.ReadTimestamp(document, "lease_until"),
        UpdatedAt = document.UpdatedAt,
    };
}
