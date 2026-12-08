using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public readonly record struct StoredEventsIndexed(int Indexed, string? NextCursor);

public readonly union IndexStoredEventsOutcome(StoredEventsIndexed, BillingStorageError);

public sealed partial class BillingStore
{
    private const string EventIdField = "stripe_event_id";
    private const string EventTypeField = "event_type";
    private const string EventPayloadField = "payload";
    private const string EventCreatedField = "event_created";
    private const string RowSubscriptionField = "subscription_id";
    private const string RowCustomerField = "customer_id";
    private const string RowUserField = "user_id";
    private const string RowStatusField = "status";
    private const string RowPeriodEndField = "period_end";
    private const string RowPlanField = "plan_id";
    private const string RowCancelField = "cancel_at_period_end";
    private const string RowSubscriptionCreatedField = "subscription_created";
    private const string RowCheckoutPaidField = "checkout_paid";
    private const string SubscriptionEventPrefix = "customer.subscription.";
    private const string ReconciledEvent = "terrascale.subscription.reconciled";
    private const string BridgedEvent = "terrascale.subscription.bridged";
    private const int IndexBatchSize = 200;

    private static readonly string[] RowFields =
    [
        EventIdField,
        EventTypeField,
        EventCreatedField,
        RowSubscriptionField,
        RowCustomerField,
        RowUserField,
        RowStatusField,
        RowPeriodEndField,
        RowPlanField,
        RowCancelField,
        RowSubscriptionCreatedField,
        RowCheckoutPaidField,
    ];

    private sealed record EventRow(
        string EventId,
        string EventType,
        long Created,
        string? SubscriptionId,
        string? CustomerId,
        string? UserId,
        string? Status,
        DateTimeOffset? PeriodEnd,
        string? PlanKey,
        bool? CancelAtPeriodEnd,
        long? SubscriptionCreated,
        bool CheckoutPaid);

    private readonly record struct ExtractedEvent(EventRow Row, string? UnrecognizedPlan);

    private readonly record struct PlanReference(string? Key, string? Unrecognized);

    private static ExtractedEvent Extract(VerifiedStripeEvent stripeEvent, string? userId, IReadOnlyList<PlanInfo> plans)
    {
        var created = stripeEvent.Created?.ToUnixTimeSeconds() ?? 0;
        if (stripeEvent.SubscriptionId is not { Length: > 0 } subscriptionId || !AffectsSubscription(stripeEvent.Type))
        {
            return new ExtractedEvent(BareRow(stripeEvent.Id, stripeEvent.Type, created), null);
        }

        var subscriptionEvent = IsSubscriptionEvent(stripeEvent.Type) || stripeEvent.Type == ReconciledEvent;
        var checkoutPaid = IsCheckoutEvent(stripeEvent.Type) && stripeEvent.PaymentStatus == PaidPaymentStatus;
        var status = subscriptionEvent
            ? stripeEvent.Type == SubscriptionDeletedEvent ? CanceledStatus : stripeEvent.Status
            : null;
        var plan = PlanReferenceOf(stripeEvent, subscriptionEvent, plans);
        var row = new EventRow(
            stripeEvent.Id,
            stripeEvent.Type,
            created,
            subscriptionId,
            stripeEvent.CustomerId,
            userId,
            status,
            stripeEvent.CurrentPeriodEnd,
            plan.Key,
            subscriptionEvent ? stripeEvent.CancelAtPeriodEnd : null,
            subscriptionEvent ? stripeEvent.SubscriptionCreated?.ToUnixTimeSeconds() : null,
            checkoutPaid);
        var grants = checkoutPaid || status is ActiveStatus or TrialingStatus;
        return new ExtractedEvent(row, grants ? plan.Unrecognized : null);
    }

    private static PlanReference PlanReferenceOf(VerifiedStripeEvent stripeEvent, bool subscriptionEvent, IReadOnlyList<PlanInfo> plans)
    {
        if (IsPaidInvoiceEvent(stripeEvent.Type))
        {
            return new PlanReference(null, null);
        }

        if (subscriptionEvent && stripeEvent.PriceId is { Length: > 0 } priceId)
        {
            return plans.FirstOrDefault(plan => plan.StripePriceId == priceId) is { } byPrice
                ? new PlanReference(byPrice.Slug, null)
                : new PlanReference(null, priceId);
        }

        if (stripeEvent.PlanSlug is not { Length: > 0 } slug)
        {
            return new PlanReference(null, null);
        }

        return plans.FirstOrDefault(plan => plan.Slug == slug && plan.Slug != FreePlanSlug) is { } bySlug
            ? new PlanReference(bySlug.Slug, null)
            : new PlanReference(null, slug);
    }

    private static EventRow BareRow(string eventId, string eventType, long created) =>
        new(eventId, eventType, created, null, null, null, null, null, null, null, null, false);

    private static bool AffectsSubscription(string type) =>
        IsSubscriptionEvent(type) || IsCheckoutEvent(type) || IsPaidInvoiceEvent(type) || type == ReconciledEvent;

    private static bool IsSubscriptionEvent(string type) =>
        type.StartsWith(SubscriptionEventPrefix, StringComparison.Ordinal);

    private static bool IsStatusRow(string type) =>
        IsSubscriptionEvent(type) || type is ReconciledEvent or BridgedEvent;

    private static bool IsCheckoutEvent(string type) =>
        type is CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent;

    private static bool IsPaidInvoiceEvent(string type) =>
        type is InvoicePaidEvent or InvoicePaymentSucceededEvent;

    private JsonElement EventDocument(EventRow row, JsonElement payload) =>
        BuildObject(writer =>
        {
            writer.WriteString(EventIdField, row.EventId);
            writer.WriteString(EventTypeField, row.EventType);
            writer.WritePropertyName(EventPayloadField);
            payload.WriteTo(writer);
            writer.WriteString("processed_at", timeProvider.GetUtcNow());
            writer.WriteBoolean(CompactedField, false);
            WriteRowFields(writer, row);
        });

    private static void WriteRowFields(Utf8JsonWriter writer, EventRow row)
    {
        writer.WriteNumber(EventCreatedField, row.Created);
        WriteOptional(writer, RowSubscriptionField, row.SubscriptionId);
        WriteOptional(writer, RowCustomerField, row.CustomerId);
        WriteOptional(writer, RowUserField, row.UserId);
        WriteOptional(writer, RowStatusField, row.Status);
        WriteOptional(writer, RowPeriodEndField, row.PeriodEnd);
        WriteOptional(writer, RowPlanField, row.PlanKey);
        WriteOptional(writer, RowCancelField, row.CancelAtPeriodEnd);
        WriteOptional(writer, RowSubscriptionCreatedField, row.SubscriptionCreated);
        writer.WriteBoolean(RowCheckoutPaidField, row.CheckoutPaid);
    }

    private static EventRow? RowFromDocument(StoredDocument doc) =>
        OptionalLong(doc.Data, EventCreatedField) is { } created && OptionalString(doc.Data, EventIdField) is { } eventId
            ? new EventRow(
                eventId,
                OptionalString(doc.Data, EventTypeField) ?? string.Empty,
                created,
                OptionalString(doc.Data, RowSubscriptionField),
                OptionalString(doc.Data, RowCustomerField),
                OptionalString(doc.Data, RowUserField),
                OptionalString(doc.Data, RowStatusField),
                OptionalDate(doc.Data, RowPeriodEndField),
                OptionalString(doc.Data, RowPlanField),
                OptionalBool(doc.Data, RowCancelField),
                OptionalLong(doc.Data, RowSubscriptionCreatedField),
                OptionalBool(doc.Data, RowCheckoutPaidField) ?? false)
            : null;

    private static EventRow? RowFromPayload(StoredDocument doc, IReadOnlyList<PlanInfo> plans) =>
        doc.Data.TryGetValue(EventPayloadField, out var payload)
            ? StripeAdapter.ParseStoredEvent(payload) switch
            {
                VerifiedStripeEvent parsed => Extract(parsed, parsed.UserId, plans).Row,
                UnreadableStoredEvent => null,
            }
            : null;

    private static EventRow UnreadableRow(StoredDocument doc) =>
        BareRow(OptionalString(doc.Data, EventIdField) ?? doc.Id, OptionalString(doc.Data, EventTypeField) ?? string.Empty, 0);

    private static FilterNode Unextracted() =>
        new(FilterOperator.IsNull, EventCreatedField);

    public async ValueTask<IndexStoredEventsOutcome> IndexStoredEventsBatchAsync(string? after, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        return plans switch
        {
            IReadOnlyList<PlanInfo> known => await IndexStoredEventsBatchAsync(known, after, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<IndexStoredEventsOutcome> IndexStoredEventsBatchAsync(IReadOnlyList<PlanInfo> plans, string? after, CancellationToken cancellationToken)
    {
        var where = after is { } cursor
            ? new FilterNode(FilterOperator.And, Children: [Unextracted(), new FilterNode(FilterOperator.Gt, "id", BuildElement(writer => writer.WriteStringValue(cursor)))])
            : Unextracted();
        var res = await engine.QueryAsync(
            Db,
            BillingEventsCol,
            new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: IndexBatchSize, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse { Items.Count: 0 } => new StoredEventsIndexed(0, null),
            QueryResponse r => await ExtractStoredEventsAsync(plans, r.Items, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<IndexStoredEventsOutcome> ExtractStoredEventsAsync(
        IReadOnlyList<PlanInfo> plans,
        IReadOnlyList<StoredDocument> page,
        CancellationToken cancellationToken)
    {
        var operations = page
            .Select(doc => new TransactionOperation(
                TransactionOpKind.Update,
                BillingEventsCol,
                doc.Id,
                BuildObject(writer => WriteRowFields(writer, RowFromPayload(doc, plans) ?? UnreadableRow(doc)))))
            .ToArray();
        var committed = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(operations), cancellationToken);
        return committed switch
        {
            TransactionResponse => new StoredEventsIndexed(page.Count, page.Count < IndexBatchSize ? null : page[^1].Id),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            UniqueConstraintFailure u => Failed(u),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private static string EventDocId(string eventId) =>
        Identifiers.IsValidDocumentId(eventId)
            ? eventId
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(eventId)))[..32];

    private static bool? OptionalBool(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? element.GetBoolean()
            : null;

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is { } text)
        {
            writer.WriteString(name, text);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is { } date)
        {
            writer.WriteString(name, date);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, bool? value)
    {
        if (value is { } flag)
        {
            writer.WriteBoolean(name, flag);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }
}
