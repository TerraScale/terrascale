using System.Text.Json.Serialization;

namespace TerraScale.Server.Features.Billing;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(PlanLimits))]
[JsonSerializable(typeof(PlanInfo))]
[JsonSerializable(typeof(PlanListResponse))]
[JsonSerializable(typeof(SubscriptionInfo))]
[JsonSerializable(typeof(CreateCheckoutRequest))]
[JsonSerializable(typeof(CheckoutSessionResponse))]
[JsonSerializable(typeof(CreatePortalRequest))]
[JsonSerializable(typeof(PortalSessionResponse))]
[JsonSerializable(typeof(WebhookReceiptResponse))]
[JsonSerializable(typeof(ProjectUsageResponse))]
public partial class BillingJsonContext : JsonSerializerContext;
