using System.Text;
using System.Text.Json;
using Stripe;

namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeAdapter
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();

    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    public VerifyWebhookOutcome VerifyWebhook(string rawBody, string? signatureHeader)
    {
        if (rawBody is null)
        {
            return new StripeInvalidSignature("Webhook payload is required.");
        }

        return VerifyWebhook(Encoding.UTF8.GetBytes(rawBody), signatureHeader);
    }

    public VerifyWebhookOutcome VerifyWebhook(ReadOnlyMemory<byte> rawBodyUtf8, string? signatureHeader)
    {
        if (_webhookSecret is not { Length: > 0 } secret)
        {
            return new StripeNotConfigured("Stripe webhook secret is not configured.");
        }

        if (signatureHeader is not { Length: > 0 } header)
        {
            return new StripeInvalidSignature("Missing Stripe-Signature header.");
        }

        try
        {
            var rawBody = StrictUtf8.GetString(rawBodyUtf8.Span);
            EventUtility.ValidateSignature(
                rawBody,
                header,
                secret,
                SignatureToleranceSeconds,
                timeProvider.GetUtcNow().ToUnixTimeSeconds());
            using var document = JsonDocument.Parse(rawBodyUtf8);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new StripeInvalidSignature("Webhook payload must be a JSON object.");
            }

            return TryExtractEvent(document.RootElement, clonePayload: true) is { } verified
                ? verified
                : new StripeInvalidSignature("Webhook payload is missing a valid event id or type.");
        }
        catch (StripeException)
        {
            return new StripeInvalidSignature("Invalid Stripe webhook signature or payload.");
        }
        catch (JsonException)
        {
            return new StripeInvalidSignature("Webhook payload is not valid JSON.");
        }
        catch (ArgumentException)
        {
            return new StripeInvalidSignature("Webhook payload is not a valid Stripe event.");
        }
        catch (InvalidOperationException)
        {
            return new StripeInvalidSignature("Webhook payload is not a valid Stripe event.");
        }
    }

    public static StoredEventOutcome ParseStoredEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("id", out _))
        {
            return new UnreadableStoredEvent("The stored payload was compacted.");
        }

        try
        {
            return TryExtractEvent(payload, clonePayload: false) is { } parsed
                ? parsed
                : new UnreadableStoredEvent("Stored Stripe event is missing a valid id or type.");
        }
        catch (JsonException ex)
        {
            return new UnreadableStoredEvent(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return new UnreadableStoredEvent(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new UnreadableStoredEvent(ex.Message);
        }
    }

    private static VerifiedStripeEvent? TryExtractEvent(JsonElement root, bool clonePayload)
    {
        if (!TryReadEnvelope(root, out var id, out var type, out var created, out var dataObject))
        {
            return null;
        }

        var bare = new VerifiedStripeEvent(
            id,
            type,
            clonePayload ? root.Clone() : root,
            CustomerId: null,
            SubscriptionId: null,
            UserId: null,
            PlanSlug: null,
            PriceId: null,
            Status: null,
            CurrentPeriodEnd: null,
            CancelAtPeriodEnd: null,
            Created: created);

        if (dataObject.ValueKind != JsonValueKind.Object)
        {
            return bare;
        }

        return Text(dataObject, "object") switch
        {
            "subscription" => FromSubscriptionJson(bare, dataObject),
            "checkout.session" => FromCheckoutSessionJson(bare, dataObject),
            "invoice" => FromInvoiceJson(bare, dataObject),
            _ => bare,
        };
    }

    private static bool TryReadEnvelope(
        JsonElement root,
        out string id,
        out string type,
        out DateTimeOffset? created,
        out JsonElement dataObject)
    {
        id = string.Empty;
        type = string.Empty;
        created = null;
        dataObject = default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seenId = false;
        var seenType = false;
        var seenCreated = false;
        var seenData = false;
        var seenObject = false;
        var data = default(JsonElement);
        foreach (var property in root.EnumerateObject())
        {
            if (property.NameEquals("id"))
            {
                if (seenId || property.Value.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                seenId = true;
                id = property.Value.GetString() ?? string.Empty;
            }
            else if (property.NameEquals("type"))
            {
                if (seenType || property.Value.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                seenType = true;
                type = property.Value.GetString() ?? string.Empty;
            }
            else if (property.NameEquals("created"))
            {
                if (seenCreated)
                {
                    return false;
                }

                seenCreated = true;
                if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var unix))
                {
                    created = FromPositiveUnixSeconds(unix);
                }
                else if (property.Value.ValueKind != JsonValueKind.Null)
                {
                    return false;
                }
            }
            else if (property.NameEquals("data"))
            {
                if (seenData)
                {
                    return false;
                }

                seenData = true;
                if (property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                {
                    return false;
                }

                data = property.Value;
            }
            else if (property.NameEquals("object"))
            {
                if (seenObject)
                {
                    return false;
                }

                seenObject = true;
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() != "event")
                {
                    return false;
                }

                if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    return false;
                }
            }
        }

        if (!IsValidEventField(id) || !IsValidEventField(type))
        {
            return false;
        }

        if (data.ValueKind == JsonValueKind.Object)
        {
            var seenDataObject = false;
            foreach (var property in data.EnumerateObject())
            {
                if (property.NameEquals("object"))
                {
                    if (seenDataObject)
                    {
                        return false;
                    }

                    seenDataObject = true;
                    if (property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                    {
                        return false;
                    }

                    dataObject = property.Value;
                }
            }
        }

        return true;
    }

    private static bool IsValidEventField(string? value) =>
        value is { Length: > 0 and <= 255 } && !value.Any(char.IsControl);

    private static VerifiedStripeEvent FromSubscription(VerifiedStripeEvent bare, Subscription subscription)
    {
        var items = subscription.Items?.Data?.Where(static item => item is not null).ToArray();
        var firstItem = items?.FirstOrDefault(static item => item.Price?.Recurring?.UsageType != "metered")
            ?? items?.FirstOrDefault();
        var inlineHobby = subscription.Items is { HasMore: false } && items is { Length: 1 }
            && Metadata(subscription.Metadata, "inlinePlan") == "hobby"
            && Metadata(subscription.Metadata, PlanSlugMetadataKey) == "hobby"
            && firstItem is { Quantity: 1, Price: { Currency: "usd", UnitAmount: BillingStore.HobbyPriceCents, Recurring: { Interval: "month", IntervalCount: 1, UsageType: "licensed" } } };
        var enterprise = firstItem is { Quantity: 1, Price: { } basePrice } && IsEnterprisePrice(basePrice);
        var itemPeriodEnd = firstItem is { } periodItem ? ToUtcOffset(periodItem.CurrentPeriodEnd) : null;
        return bare with
        {
            CustomerId = NonEmpty(subscription.CustomerId),
            SubscriptionId = NonEmpty(subscription.Id),
            UserId = Metadata(subscription.Metadata, UserIdMetadataKey),
            PlanSlug = enterprise ? "enterprise" : inlineHobby ? "hobby" : null,
            PriceId = !enterprise && !inlineHobby && firstItem is { Price: { } price } ? NonEmpty(price.Id) : null,
            Status = NonEmpty(subscription.Status),
            CurrentPeriodEnd = itemPeriodEnd ?? LegacySubscriptionPeriodEnd(subscription),
            CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
            SubscriptionCreated = ToUtcOffset(subscription.Created),
        };
    }

    private static DateTimeOffset? LegacySubscriptionPeriodEnd(Subscription subscription) =>
        subscription.RawJsonElement is { ValueKind: JsonValueKind.Object } raw
        && raw.TryGetProperty("current_period_end", out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt64(out var unix)
            ? FromPositiveUnixSeconds(unix)
            : null;

    private static VerifiedStripeEvent FromSubscriptionJson(VerifiedStripeEvent bare, JsonElement subscription)
    {
        var itemsObject = Property(subscription, "items");
        var itemsData = Property(itemsObject, "data");
        var itemCount = 0;
        var hasFirstAny = false;
        var firstAny = default(JsonElement);
        var hasFirstNonMetered = false;
        var firstNonMetered = default(JsonElement);
        if (itemsData.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsData.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                itemCount++;
                if (!hasFirstAny)
                {
                    hasFirstAny = true;
                    firstAny = item;
                }

                if (!hasFirstNonMetered && Text(Property(Property(item, "price"), "recurring"), "usage_type") != "metered")
                {
                    hasFirstNonMetered = true;
                    firstNonMetered = item;
                }
            }
        }

        var hasFirstItem = hasFirstNonMetered || hasFirstAny;
        var firstItem = hasFirstNonMetered ? firstNonMetered : firstAny;
        var price = hasFirstItem ? Property(firstItem, "price") : default;
        var recurring = Property(price, "recurring");
        var inlineHobby = itemsObject.ValueKind == JsonValueKind.Object
            && Bool(itemsObject, "has_more") != true
            && itemCount == 1
            && MetadataValue(subscription, "inlinePlan") == "hobby"
            && MetadataValue(subscription, PlanSlugMetadataKey) == "hobby"
            && hasFirstItem
            && Long(firstItem, "quantity") == 1
            && price.ValueKind == JsonValueKind.Object
            && Text(price, "currency") == "usd"
            && Long(price, "unit_amount") == BillingStore.HobbyPriceCents
            && Text(recurring, "interval") == "month"
            && Long(recurring, "interval_count") == 1
            && Text(recurring, "usage_type") == "licensed";
        var enterprise = hasFirstItem
            && Long(firstItem, "quantity") == 1
            && IsEnterprisePrice(price);
        var itemPeriodEnd = hasFirstItem ? PositiveUnixTimestamp(firstItem, "current_period_end") : null;
        return bare with
        {
            CustomerId = ExpandableId(subscription, "customer"),
            SubscriptionId = Text(subscription, "id"),
            UserId = MetadataValue(subscription, UserIdMetadataKey),
            PlanSlug = enterprise ? "enterprise" : inlineHobby ? "hobby" : null,
            PriceId = !enterprise && !inlineHobby && hasFirstItem ? ExpandableId(firstItem, "price") : null,
            Status = Text(subscription, "status"),
            CurrentPeriodEnd = itemPeriodEnd ?? PositiveUnixTimestamp(subscription, "current_period_end"),
            CancelAtPeriodEnd = Bool(subscription, "cancel_at_period_end") ?? false,
            SubscriptionCreated = PositiveUnixTimestamp(subscription, "created"),
        };
    }

    private static bool IsEnterprisePrice(JsonElement price)
    {
        if (price.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var recurring = Property(price, "recurring");
        return Text(price, "lookup_key") == "terrascale_enterprise_999_usd_monthly"
            && Text(price, "currency") == "usd"
            && Long(price, "unit_amount") == 99_900
            && Text(recurring, "interval") == "month"
            && Long(recurring, "interval_count") == 1
            && Text(recurring, "usage_type") == "licensed";
    }

    private static VerifiedStripeEvent FromCheckoutSessionJson(VerifiedStripeEvent bare, JsonElement session) =>
        bare with
        {
            CustomerId = ExpandableId(session, "customer"),
            SubscriptionId = ExpandableId(session, "subscription"),
            UserId = MetadataValue(session, UserIdMetadataKey) ?? Text(session, "client_reference_id"),
            PlanSlug = MetadataValue(session, PlanSlugMetadataKey),
            PaymentStatus = Text(session, "payment_status"),
        };

    private static VerifiedStripeEvent FromInvoiceJson(VerifiedStripeEvent bare, JsonElement invoice)
    {
        var parent = Property(invoice, "parent");
        var hasParent = parent.ValueKind == JsonValueKind.Object;
        var details = hasParent ? Property(parent, "subscription_details") : default;
        var hasDetails = details.ValueKind == JsonValueKind.Object;
        var legacyMetadata = !hasParent ? Property(Property(invoice, "subscription_details"), "metadata") : default;
        var periodEnd = ModernInvoicePeriodEnd(invoice);
        if (periodEnd is null && !hasParent)
        {
            periodEnd = LegacyInvoicePeriodEnd(invoice);
        }

        return bare with
        {
            Invoice = Text(invoice, "id") is { } id
                ? new InvoiceReview(id, Bool(invoice, "livemode") ?? false, Long(invoice, "total") ?? 0, Long(invoice, "amount_paid") ?? 0, Text(invoice, "currency"))
                : null,
            CustomerId = ExpandableId(invoice, "customer"),
            Status = Text(invoice, "status"),
            SubscriptionId = hasDetails ? ExpandableId(details, "subscription") : !hasParent ? ExpandableId(invoice, "subscription") : null,
            UserId = hasDetails ? MetadataValue(details, UserIdMetadataKey) : Text(legacyMetadata, UserIdMetadataKey),
            PlanSlug = hasDetails ? MetadataValue(details, PlanSlugMetadataKey) : Text(legacyMetadata, PlanSlugMetadataKey),
            CurrentPeriodEnd = periodEnd,
        };
    }

    private static DateTimeOffset? ModernInvoicePeriodEnd(JsonElement invoice)
    {
        var data = Property(Property(invoice, "lines"), "data");
        if (data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        DateTimeOffset? latest = null;
        foreach (var line in data.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var itemDetails = Property(Property(line, "parent"), "subscription_item_details");
            if (itemDetails.ValueKind != JsonValueKind.Object || Bool(itemDetails, "proration") == true)
            {
                continue;
            }

            if (PositiveUnixTimestamp(Property(line, "period"), "end") is { } candidate
                && (latest is null || candidate > latest))
            {
                latest = candidate;
            }
        }

        return latest;
    }

    private static DateTimeOffset? LegacyInvoicePeriodEnd(JsonElement invoice)
    {
        var data = Property(Property(invoice, "lines"), "data");
        if (data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        DateTimeOffset? latest = null;
        foreach (var line in data.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (Text(line, "type") != "subscription" || Bool(line, "proration") == true)
            {
                continue;
            }

            if (PositiveUnixTimestamp(Property(line, "period"), "end") is { } candidate
                && (latest is null || candidate > latest))
            {
                latest = candidate;
            }
        }

        return latest;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? NonEmpty(text.GetString()) : null;

    private static long? Long(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var parsed) ? parsed : null;

    private static bool? Bool(JsonElement value, string name) =>
        Property(value, name).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };

    private static string? ExpandableId(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind switch
        {
            JsonValueKind.String => NonEmpty(property.GetString()),
            JsonValueKind.Object => Text(property, "id"),
            _ => null,
        };
    }

    private static string? MetadataValue(JsonElement value, string key) =>
        Text(Property(value, "metadata"), key);

    private static DateTimeOffset? PositiveUnixTimestamp(JsonElement value, string name) =>
        Long(value, name) is { } unix ? FromPositiveUnixSeconds(unix) : null;

    private static DateTimeOffset? FromPositiveUnixSeconds(long unix) =>
        unix > 0 && unix >= MinUnixSeconds && unix <= MaxUnixSeconds
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : null;

    private static DateTimeOffset? ToUtcOffset(DateTime value) =>
        value <= DateTime.UnixEpoch ? null : new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
