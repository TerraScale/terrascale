using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed record ProviderCheckoutPending(
    string OrderId,
    string Provider,
    string UserId,
    string PlanSlug,
    long AmountCents,
    string Currency,
    DateTimeOffset ExpiresAt);

public readonly union ProviderCheckoutLookupOutcome(ProviderCheckoutPending, BillingNotFound, BillingStorageError);

public sealed partial class BillingStore
{
    private const string ProviderCheckoutEvent = "terrascale.provider.checkout";
    private const string ProviderCheckoutRowPrefix = "TSORD_";

    public async ValueTask<CheckoutRecordOutcome> RecordProviderCheckoutAsync(
        string provider,
        string orderId,
        string userId,
        string planSlug,
        long amountCents,
        string currency,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        var eventId = ProviderCheckoutEventId(orderId);
        var row = new EventRow(
            eventId,
            ProviderCheckoutEvent,
            timeProvider.GetUtcNow().ToUnixTimeSeconds(),
            null,
            null,
            userId,
            null,
            expiresAt,
            null,
            null,
            null,
            false);
        var payload = BuildObject(writer =>
        {
            writer.WriteString("source", "provider_checkout");
            writer.WriteString("provider", provider);
            writer.WriteString("order_id", orderId);
            writer.WriteString("user_id", userId);
            writer.WriteString("plan_slug", planSlug);
            writer.WriteNumber("amount_cents", amountCents);
            writer.WriteString("currency", currency);
            writer.WriteString("expires_at", expiresAt);
        });
        return await InsertLinkRowAsync(row, payload, cancellationToken) is { } failed ? failed : new CheckoutRecorded();
    }

    public async ValueTask<ProviderCheckoutLookupOutcome> FindProviderCheckoutAsync(
        string provider,
        string orderId,
        CancellationToken cancellationToken)
    {
        if (orderId.Length is 0 or > 128)
        {
            return new BillingNotFound("Checkout order not found.");
        }

        var result = await engine.GetDocumentAsync(Db, BillingEventsCol, ProviderCheckoutEventId(orderId), cancellationToken: cancellationToken);
        return result switch
        {
            StoredDocument doc => DecodeProviderCheckout(doc, provider, orderId),
            DocumentNotFound => new BillingNotFound("Checkout order not found."),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static ProviderCheckoutLookupOutcome DecodeProviderCheckout(StoredDocument doc, string expectedProvider, string expectedOrderId)
    {
        if (!doc.Data.TryGetValue(EventPayloadField, out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return new BillingNotFound("Checkout order payload is unavailable.");
        }

        var provider = JsonOptionalString(payload, "provider");
        var orderId = JsonOptionalString(payload, "order_id");
        var userId = JsonOptionalString(payload, "user_id");
        var planSlug = JsonOptionalString(payload, "plan_slug");
        var currency = JsonOptionalString(payload, "currency");
        var amountCents = JsonOptionalLong(payload, "amount_cents");
        var expiresAt = JsonOptionalDate(payload, "expires_at");
        if (!string.Equals(provider, expectedProvider, StringComparison.Ordinal)
            || !string.Equals(orderId, expectedOrderId, StringComparison.Ordinal)
            || userId is not { Length: > 0 }
            || planSlug is not { Length: > 0 }
            || currency is not { Length: > 0 }
            || amountCents is not > 0
            || expiresAt is null)
        {
            return new BillingNotFound("Checkout order does not match.");
        }

        return new ProviderCheckoutPending(expectedOrderId, expectedProvider, userId, planSlug, amountCents.Value, currency, expiresAt.Value);
    }

    private static string ProviderCheckoutEventId(string orderId) =>
        $"{ProviderCheckoutRowPrefix}{RowHash(orderId)}";

    private static string? JsonOptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? JsonOptionalLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed)
            ? parsed
            : null;

    private static DateTimeOffset? JsonOptionalDate(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var parsed)
            ? parsed
            : null;
}
