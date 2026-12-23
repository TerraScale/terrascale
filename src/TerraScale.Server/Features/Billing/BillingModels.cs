using System.Text.Json;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server.Features.Billing;

public sealed record PlanLimits(
    int MaxProjects,
    int MaxDatabasesPerProject,
    int MaxBucketsPerProject,
    long MaxStorageBytes,
    long MaxMonthlyRequests)
{
    public int? MaxRegionsPerDatabase { get; init; }

    internal PlanLimits ForPlan(string slug) => this with
    {
        MaxRegionsPerDatabase = RegionsFor(slug),
    };

    internal static int? RegionsFor(string slug) => slug switch { "free" or "hobby" => 1, "pro" => 3, _ => null };
}

public sealed record FreeReadCdnPolicy(int MaxAgeSeconds, int StaleWhileRevalidateSeconds, int ReadTokenTtlSeconds);

public sealed record PlanInfo(
    string Id,
    string Slug,
    string Name,
    long MonthlyPriceCents,
    string Currency,
    string? StripePriceId,
    PlanLimits Limits)
{
    public FreeReadCdnPolicy? FreeReadCdn { get; init; }

    public string? UsageBilling { get; init; }

    public int? PerMillionRequestsCents => Slug switch { "pro" => 75, "enterprise" => 65, _ => null };

    public int? PerGiBMonthCents => Slug == "enterprise" ? 80 : null;

    public int? PerExtraGiBMonthCents => Slug == "pro" ? ProExtraGiBMonthCents : null;

    public long? MaxAuthorizedStorageBytes => Slug == "pro" ? ProMaxAuthorizedStorageBytes : null;

    internal const int ProExtraGiBMonthCents = 100;

    internal const long ProMaxAuthorizedStorageBytes = 500L * 1_073_741_824L;
}

public sealed record PlanListResponse(IReadOnlyList<PlanInfo> Items);

public sealed record PaymentProviderInfo(
    string Id,
    string Name,
    string Kind,
    string Currency,
    bool SupportsRecurring,
    bool SupportsPortal,
    bool SupportsPix,
    IReadOnlyList<string> PlanSlugs,
    IReadOnlyDictionary<string, long>? PlanPricesCents = null);

public sealed record PaymentProviderListResponse(IReadOnlyList<PaymentProviderInfo> Items);

public sealed record SubscriptionInfo(
    string Id,
    string UserId,
    string PlanSlug,
    string PlanName,
    string Status,
    string? StripeCustomerId,
    string? StripeSubscriptionId,
    DateTimeOffset? CurrentPeriodEnd,
    bool CancelAtPeriodEnd,
    PlanLimits Limits)
{
    public IReadOnlyList<long> StorageBreaks { get; init; } = [];

    public string Provider => string.Equals(PlanSlug, BillingStore.PlatformPlanSlug, StringComparison.Ordinal)
        ? PaymentProviderIds.Platform
        : StripeSubscriptionId is { Length: > 0 } sub
            ? PaymentProviderIds.ProviderOfSubscription(sub)
            : StripeCustomerId is { Length: > 0 } cust
                ? PaymentProviderIds.ProviderOfCustomer(cust)
                : PaymentProviderIds.Stripe;

    public bool SupportsPortal => PaymentProviderIds.SupportsPortal(Provider);

    public bool SupportsMeteredUsage => PaymentProviderIds.SupportsMeteredUsage(Provider);
}

public sealed record SubscriptionResponse(
    string Id,
    string UserId,
    string PlanSlug,
    string PlanName,
    string Status,
    string? StripeCustomerId,
    string? StripeSubscriptionId,
    DateTimeOffset? CurrentPeriodEnd,
    bool CancelAtPeriodEnd,
    PlanLimits Limits,
    bool CheckoutBlocked,
    string? CheckoutBlockedReason)
{
    public string Provider { get; init; } = PaymentProviderIds.Stripe;

    public bool SupportsPortal { get; init; } = true;

    public bool SupportsMeteredUsage { get; init; } = true;
}

public sealed record CreateCheckoutRequest(string PlanSlug, string SuccessUrl, string CancelUrl, string? Provider = null);

public sealed record CheckoutSessionResponse(string SessionId, string Url, string? Provider = null);

public sealed record CreatePortalRequest(string ReturnUrl);

public sealed record PortalSessionResponse(string Url);

public sealed record BillingTransition(
    string UserId,
    string PreviousPlanSlug,
    string PreviousPlanName,
    string NewPlanSlug,
    string NewPlanName,
    string PreviousStatus,
    string NewStatus,
    bool PreviousCancelAtPeriodEnd,
    bool CancelAtPeriodEnd,
    DateTimeOffset? CurrentPeriodEnd)
{
    internal string? SubscriptionId { get; init; }
}

public sealed record WebhookReceiptResponse(bool Received, string EventId, string EventType, bool Duplicate);

public sealed record ProjectUsageResponse(
    string ProjectId,
    string Period,
    string PlanSlug,
    int DatabasesCount,
    int BucketsCount,
    int ObjectsCount,
    long StorageBytes,
    int ApiKeysCount,
    long MonthlyRequests,
    PlanLimits Limits,
    string SubscriptionStatus,
    string EffectivePlanSlug,
    long ObjectBytes,
    long DatabaseBytes,
    long BackupBytes)
{
    public long MonthlyRowsRead { get; init; }
    public long MonthlyRowsWritten { get; init; }
    public long MonthlyFrames { get; init; }
    public long MonthlyBytesIn { get; init; }
    public long MonthlyBytesOut { get; init; }
    public bool PlanOverride { get; init; }
    public int? RequestAlertPercent { get; init; }
    public int? StorageAlertPercent { get; init; }
    public long FunctionCodeBytes { get; init; }
}

public sealed record SetProjectPlanRequest(string PlanSlug, string? Note = null);

public sealed record ProjectPlanOverrideInfo(
    string ProjectId,
    string? ProjectName,
    string? OwnerId,
    string PlanSlug,
    string PlanName,
    PlanLimits Limits,
    string GrantedBy,
    DateTimeOffset UpdatedAt,
    string? Note = null);

public sealed record ProjectPlanOverrideListResponse(IReadOnlyList<ProjectPlanOverrideInfo> Items);

public sealed record AccountUsageResponse(
    string UserId,
    string Period,
    string PlanSlug,
    string EffectivePlanSlug,
    string SubscriptionStatus,
    int ProjectsCount,
    int DatabasesCount,
    int BucketsCount,
    int ObjectsCount,
    int ApiKeysCount,
    long ObjectBytes,
    long DatabaseBytes,
    long BackupBytes,
    long StorageBytes,
    long MonthlyRequests,
    PlanLimits Limits,
    IReadOnlyList<ProjectUsageResponse> Items)
{
    public long FunctionCodeBytes { get; init; }
    public long MonthlyRowsRead { get; init; }
    public long MonthlyRowsWritten { get; init; }
    public long MonthlyFrames { get; init; }
    public long MonthlyBytesIn { get; init; }
    public long MonthlyBytesOut { get; init; }
    public long? EstimatedMonthlyCostCents { get; init; }
    public RequestBudget? RequestBudget { get; init; }
    public int? RequestAlertPercent { get; init; }
    public int? StorageAlertPercent { get; init; }
    public StorageBudget? StorageBudget { get; init; }
    public string? SpendingCapsBlockedReason { get; init; }
}

public sealed record RequestBudget(
    int RateCentsPerMillion,
    int CapCents,
    long RequestLimit,
    long ExtraRequests,
    int EstimatedExtraCents,
    bool Stopped);

public sealed record SetRequestBudget(string Period, string PlanSlug, int RateCentsPerMillion, int? CapCents);

public sealed record StorageBudget(
    int RateCentsPerGiBMonth,
    int ExtraGiB,
    int MinExtraGiB,
    int MaxExtraGiB,
    long IncludedBytes,
    long StorageLimitBytes,
    long BillableBytes,
    long BilledByteHours,
    int EstimatedExtraCents,
    int MaxMonthlyCents);

public sealed record SetStorageBudget(string PlanSlug, int RateCentsPerGiBMonth, int? ExtraGiB);

public sealed record InvoiceReview(string InvoiceId, bool LiveMode, long Total, long AmountPaid, string? Currency);

public sealed record VerifiedStripeEvent(
    string Id,
    string Type,
    JsonElement Payload,
    string? CustomerId,
    string? SubscriptionId,
    string? UserId,
    string? PlanSlug,
    string? PriceId,
    string? Status,
    DateTimeOffset? CurrentPeriodEnd,
    bool? CancelAtPeriodEnd,
    string? PaymentStatus = null,
    DateTimeOffset? Created = null,
    DateTimeOffset? SubscriptionCreated = null,
    InvoiceReview? Invoice = null);
