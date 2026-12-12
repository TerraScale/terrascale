namespace TerraScale.Sdk;

public sealed record PlanLimits(
    int MaxProjects,
    int MaxDatabasesPerProject,
    int MaxBucketsPerProject,
    long MaxStorageBytes,
    long MaxMonthlyRequests)
{
    public int? MaxMembersPerProject { get; init; }
}

public sealed record BillingPlan(
    string Id,
    string Slug,
    string Name,
    long MonthlyPriceCents,
    string Currency,
    string? StripePriceId,
    PlanLimits Limits)
{
    public int? PerMillionRequestsCents { get; init; }

    public int? PerGiBMonthCents { get; init; }
}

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
}

public sealed record CheckoutRequest(string PlanSlug, string SuccessUrl, string CancelUrl);

public sealed record CheckoutSession(string SessionId, string Url);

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
    public string? SubscriptionStatus { get; init; }

    public string? EffectivePlanSlug { get; init; }

    public long ObjectBytes { get; init; }

    public long DatabaseBytes { get; init; }

    public long BackupBytes { get; init; }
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
    public long? EstimatedMonthlyCostCents { get; init; }
}
