using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed record WebhookEventRow(string Id, string EventId);

public readonly union WebhookEventRowsOutcome(IReadOnlyList<WebhookEventRow>, WebhookStorageFailure);

public sealed partial class WebhookStore
{
    public const int MaxEventRowsPerQuery = 1000;

    private readonly record struct EventPage(IReadOnlyList<StoredDocument> Documents, string? Failure);

    public async ValueTask<WebhookEventRowsOutcome> ListEventRowsAsync(
        string webhookId,
        IReadOnlyCollection<string> eventIds,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        var rows = new List<WebhookEventRow>();
        var events = JsonSerializer.SerializeToElement(eventIds.ToArray(), ServerJson.Options);
        var upper = new FilterNode(FilterOperator.Lte, "id", SystemDocuments.ToElement(WebhookPayloads.DeliveryIdCeiling(to)));
        var lower = new FilterNode(FilterOperator.Gte, "id", SystemDocuments.ToElement(WebhookPayloads.DeliveryIdFloor(from)));
        while (true)
        {
            var listed = await engine.QueryAsync(
                SystemStore.SystemDb,
                DeliveriesCollection,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.And, Children: [Eq("webhook_id", webhookId), lower, upper, new FilterNode(FilterOperator.In, "event_id", events)]),
                    Sort: [new SortSpec("id")],
                    Select: ["id", "event_id"],
                    Limit: MaxEventRowsPerQuery,
                    IncludeTotal: false),
                cancellationToken);
            var (documents, failure) = listed switch
            {
                QueryResponse response => new EventPage(response.Items, null),
                CollectionNotFound => new EventPage([], null),
                EngineValidationFailure v => new EventPage([], v.Message),
                StorageFailure s => new EventPage([], s.Detail),
            };
            if (failure is not null)
            {
                return new WebhookStorageFailure(failure);
            }

            foreach (var document in documents)
            {
                rows.Add(new WebhookEventRow(document.Id, SystemDocuments.ReadRequiredString(document, "event_id")));
            }

            if (documents.Count < MaxEventRowsPerQuery)
            {
                return rows;
            }

            lower = new FilterNode(FilterOperator.Gt, "id", SystemDocuments.ToElement(documents[^1].Id));
        }
    }
}
