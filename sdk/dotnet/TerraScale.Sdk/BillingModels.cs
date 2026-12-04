namespace TerraScale.Sdk;

public sealed record PlanLimits(
    int MaxProjects,
    int MaxDatabasesPerProject,
    int MaxBucketsPerProject,
    long MaxStorageBytes,
    long MaxMonthlyRequests);

public sealed record BillingPlan(
    string Id,
    string Slug,
    string Name,
    long MonthlyPriceCents,
    string Currency,
    string? StripePriceId,
    PlanLimits Limits);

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
    PlanLimits Limits);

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
    PlanLimits Limits);
