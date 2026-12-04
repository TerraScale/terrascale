using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Sdk;

public sealed record BillingPlan(
    string Id,
    string Name,
    long PriceCents,
    string Currency,
    string Interval,
    string? Description = null,
    IReadOnlyList<string>? Features = null);

public sealed record BillingSubscription(
    string PlanId,
    string Status,
    DateTimeOffset? CurrentPeriodEnd = null,
    bool CancelAtPeriodEnd = false);

public sealed record CheckoutRequest(string PlanId, Uri SuccessUrl, Uri CancelUrl);

public sealed record CheckoutSession(string Id, Uri Url);

public sealed record BillingPortalRequest(Uri ReturnUrl);

public sealed record BillingPortalSession(Uri Url);

public sealed record ProjectUsage(
    string ProjectId,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    long Requests,
    long Documents,
    long StorageBytes,
    long Databases,
    long Buckets);

[JsonConverter(typeof(BillingPlanListConverter))]
internal sealed record BillingPlanList(IReadOnlyList<BillingPlan> Items);

internal sealed class BillingPlanListConverter : JsonConverter<BillingPlanList>
{
    public override BillingPlanList Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            return ReadPlans(ref reader) is { } plans
                ? new BillingPlanList(plans)
                : throw new JsonException("Billing plan array was null.");
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected a billing plan array or an object with an 'items' array.");
        }

        IReadOnlyList<BillingPlan>? items = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isItems = reader.ValueTextEquals("items"u8);
            reader.Read();
            if (isItems)
            {
                items = ReadPlans(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return items is { } list
            ? new BillingPlanList(list)
            : throw new JsonException("Billing plan response is missing the 'items' array.");
    }

    public override void Write(Utf8JsonWriter writer, BillingPlanList value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        JsonSerializer.Serialize(writer, value.Items, SdkJsonContext.Default.IReadOnlyListBillingPlan);
    }

    private static IReadOnlyList<BillingPlan>? ReadPlans(ref Utf8JsonReader reader) =>
        JsonSerializer.Deserialize(ref reader, SdkJsonContext.Default.IReadOnlyListBillingPlan);
}
