using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed record AppPayment(string Reference, string Receipt, int Amount, string Currency, string Mode);
public sealed record CheckoutOrder(AppPayment Payment, string UserId, string Page, string Merchant, DateTimeOffset Created,
    string Session = "", bool Confirmed = false, bool Applied = false, CheckoutReturn? Origin = null,
    string? TenantId = null, string? AuthApp = null, string? AttentionReason = null, DateTimeOffset? ClaimUntil = null);
public sealed record SavedOrder(CheckoutOrder Order, DateTimeOffset UpdatedAt);
public readonly record struct MissingOrder;
public readonly union PaymentLookup(SavedOrder, MissingOrder, HostingError);
public readonly union PaymentSaved(SavedOrder, HostingError);

public sealed class PaymentStore(DocumentEngine engine, HostingDatabase database, AppQuota quota)
{
    private static string OrderId(AppKey key, string reference) =>
        key.Id + "_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{key.Id}/{reference}")));

    internal async ValueTask<PaymentLookup> ReadAsync(AppKey key, string reference, CancellationToken ct) =>
        await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Payments, OrderId(key, reference), cancellationToken: ct) switch
        {
            StoredDocument document => Decode(document, key, reference),
            DocumentNotFound => new MissingOrder(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };

    private static PaymentLookup Decode(StoredDocument document, AppKey key, string reference)
    {
        if (!document.Data.TryGetValue("project_id", out var project) || project.ValueKind != JsonValueKind.String
            || !project.ValueEquals(key.ProjectId) || !document.Data.TryGetValue("app_id", out var app)
            || app.ValueKind != JsonValueKind.String || !app.ValueEquals(key.Id)
            || !document.Data.TryGetValue("payment", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Storage();
        }

        try
        {
            var order = payload.Deserialize<CheckoutOrder>(HostingJson.Options);
            return order is { Payment.Receipt.Length: 32, UserId.Length: 32, Merchant.Length: > 0 }
                && order.Payment.Reference == reference && AppUrlRules.IsPageUrl(order.Page)
                ? new SavedOrder(order, document.UpdatedAt)
                : HostingError.Storage();
        }
        catch (JsonException)
        {
            return HostingError.Storage();
        }
    }

    private static JsonElement Payload(AppKey key, CheckoutOrder order) =>
        JsonSerializer.SerializeToElement(new { project_id = key.ProjectId, app_id = key.Id, payment = order }, HostingJson.Options);

    internal async ValueTask<PaymentSaved> CreateAsync(AppKey key, CheckoutOrder order, CancellationToken ct)
    {
        var payload = Payload(key, order);
        var id = OrderId(key, order.Payment.Reference);
        SavedOrder? saved = null;
        var admission = await quota.WriteAsync(key, JsonSerializer.SerializeToUtf8Bytes(payload, HostingJson.Options).Length + 256,
            async token =>
            {
                var result = await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.Payments, payload, id, token);
                return result switch
                {
                    StoredDocument document => Save(document),
                    UniqueConstraintFailure => HostingError.Conflict(),
                    ForeignKeyFailure => HostingError.Missing(),
                    CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
                };
            }, ct);

        return admission switch
        {
            HostingSuccess => saved!,
            HostingError error => error,
        };

        HostingResult Save(StoredDocument document)
        {
            saved = new SavedOrder(order, document.UpdatedAt);
            return new HostingSuccess();
        }
    }

    internal async ValueTask<PaymentSaved> SaveAsync(AppKey key, SavedOrder stored, CheckoutOrder next, CancellationToken ct) =>
        await engine.UpdateDocumentConditionalAsync(database.DatabaseKey, HostingSchema.Payments, OrderId(key, next.Payment.Reference),
            Payload(key, next), partial: false, stored.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), ct) switch
        {
            StoredDocument document => new SavedOrder(next, document.UpdatedAt),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => HostingError.Conflict(),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
}
