namespace TerraScale;

public sealed record PlanLimits(
    int MaxProjects,
    int MaxDatabasesPerProject,
    int MaxBucketsPerProject,
    long MaxStorageBytes,
    long MaxMonthlyRequests)
{
    public int? MaxRegionsPerDatabase { get; init; }
    public int? MaxAppsPerProject { get; init; }
}

public sealed record FreeReadCdnPolicy(int MaxAgeSeconds, int StaleWhileRevalidateSeconds, int ReadTokenTtlSeconds);

public sealed record BillingPlan(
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

    public int? PerMillionRequestsCents { get; init; }

    public int? PerGiBMonthCents { get; init; }

    public int? PerExtraGiBMonthCents { get; init; }

    public long? MaxAuthorizedStorageBytes { get; init; }
}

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

public sealed record BillingSubscription(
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
    public bool? CheckoutBlocked { get; init; }

    public string? CheckoutBlockedReason { get; init; }

    public string? Provider { get; init; }

    public bool? SupportsPortal { get; init; }

    public bool? SupportsMeteredUsage { get; init; }
}

public sealed record CheckoutRequest(string PlanSlug, string SuccessUrl, string CancelUrl, string? Provider = null);

public sealed record CheckoutSession(string SessionId, string Url, string? Provider = null);

public sealed record BillingPortalRequest(string ReturnUrl);

public sealed record BillingPortalSession(string Url);

public sealed record ProjectUsage(
    string ProjectId,
    string Period,
    string PlanSlug,
    int DatabasesCount,
    int BucketsCount,
    int ObjectsCount,
    long StorageBytes,
    int ApiKeysCount,
    long MonthlyRequests,
    PlanLimits Limits)
{
    public long MonthlyRowsRead { get; init; }
    public long MonthlyRowsWritten { get; init; }
    public long MonthlyFrames { get; init; }
    public long MonthlyBytesIn { get; init; }
    public long MonthlyBytesOut { get; init; }
    public string? SubscriptionStatus { get; init; }

    public string? EffectivePlanSlug { get; init; }

    public long ObjectBytes { get; init; }

    public long DatabaseBytes { get; init; }

    public long BackupBytes { get; init; }

    public long FunctionCodeBytes { get; init; }
    public long AppStorageBytes { get; init; }

    public bool PlanOverride { get; init; }

    public int? RequestAlertPercent { get; init; }

    public int? StorageAlertPercent { get; init; }
}

public sealed record AccountUsage(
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
    IReadOnlyList<ProjectUsage> Items)
{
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
    public long FunctionCodeBytes { get; init; }
    public long AppStorageBytes { get; init; }
}

public sealed record RequestBudget(
    int RateCentsPerMillion,
    int CapCents,
    long RequestLimit,
    long ExtraRequests,
    int EstimatedExtraCents,
    bool Stopped);

public sealed record SetRequestBudget(string Period, string PlanSlug, int RateCentsPerMillion, int CapCents);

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

public sealed record SetStorageBudget(string PlanSlug, int RateCentsPerGiBMonth, int ExtraGiB);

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

public readonly record struct ProjectPlanCleared;
