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
        string originNode,
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                Eq("origin_node", originNode),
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

    public async ValueTask<WebhookDeliveriesOutcome> ListWebhookDeliveriesAsync(string webhookId, CancellationToken cancellationToken)
    {
        var first = await QueryDeliveriesAsync(webhookId, 0, cancellationToken);
        return first switch
        {
            QueryResponse response when response.Total > response.Items.Count => await ListTailAsync(webhookId, response.Total, cancellationToken),
            QueryResponse response => Newest(response),
            CollectionNotFound => Array.Empty<WebhookDeliveryRecord>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveryOutcome> RecordAttemptAsync(
        string deliveryId,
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
        };
        var updated = await engine.UpdateDocumentAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            deliveryId,
            SystemDocuments.BuildJson(values),
            partial: true,
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument document => ToDelivery(document),
            DocumentNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookDeliveriesOutcome> ListTailAsync(string webhookId, long total, CancellationToken cancellationToken)
    {
        var offset = (int)Math.Max(0, Math.Min(int.MaxValue, total - MaxDeliveriesListed));
        var tail = await QueryDeliveriesAsync(webhookId, offset, cancellationToken);
        return tail switch
        {
            QueryResponse response => Newest(response),
            CollectionNotFound => Array.Empty<WebhookDeliveryRecord>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private ValueTask<QueryDocumentsOutcome> QueryDeliveriesAsync(string webhookId, int offset, CancellationToken cancellationToken) =>
        engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(Where: Eq("webhook_id", webhookId), Limit: MaxDeliveriesListed, Offset: offset),
            cancellationToken);

    private static WebhookDeliveryRecord[] Newest(QueryResponse response) =>
        [.. response.Items.Select(ToDelivery).OrderByDescending(static delivery => delivery.CreatedAt).ThenByDescending(static delivery => delivery.Id, StringComparer.Ordinal)];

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
        document.CreatedAt);
}
