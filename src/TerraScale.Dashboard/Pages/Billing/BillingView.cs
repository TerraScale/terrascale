using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Billing;

public sealed record BillingTabModel(
    string? ProjectId,
    IReadOnlyList<BillingPlan> Plans,
    DashboardError? PlansError,
    BillingSubscription? Subscription,
    DashboardError? SubscriptionError,
    ProjectUsage? Usage,
    DashboardError? UsageError,
    bool StripeEnabled,
    string LiveLabel)
{
    public string CheckoutUrl => ConsoleActions.Url(BillingView.Key, "checkout", ProjectId);

    public string PortalUrl => ConsoleActions.Url(BillingView.Key, "portal", ProjectId);

    public string CurrentSlug => Subscription?.PlanSlug ?? Usage?.PlanSlug ?? BillingView.FreeSlug;

    public bool HasStripeCustomer => Subscription?.StripeCustomerId is { Length: > 0 };

    public BillingPlan? CurrentPlan => Plans.FirstOrDefault(plan => string.Equals(plan.Slug, CurrentSlug, StringComparison.Ordinal));
}

public static class BillingView
{
    public const string Key = "billing";
    public const string FreeSlug = "free";

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal)
    {
        "subscriptions",
        "plans",
        "projects",
        "databases",
        "buckets",
        "objects",
        "api_keys",
    };

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        DashboardLiveKinds.BillingUpdated,
        DashboardLiveKinds.MetricsFlushed,
        DashboardLiveKinds.FileUploaded,
        DashboardLiveKinds.FileDeleted,
        DashboardLiveKinds.DatabaseDeleted,
        DashboardLiveKinds.ProjectDeleted,
    };

    private static readonly Dictionary<string, string> StatusTones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["active"] = DashboardTones.Ok,
        ["trialing"] = DashboardTones.Info,
        ["past_due"] = DashboardTones.Warn,
        ["incomplete"] = DashboardTones.Warn,
        ["unpaid"] = DashboardTones.Danger,
        ["canceled"] = DashboardTones.Danger,
        ["incomplete_expired"] = DashboardTones.Danger,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return Kinds.Contains(live.Kind)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static DatastarResponse Fragment(DashboardTabScope scope, DashboardOptions options, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, options, null, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardOptions options,
        DashboardLiveEvent? trigger,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        var billing = scope.Client.Billing;
        var (plans, plansError) = PlansOf(await billing.ListPlansAsync(cancellationToken));
        var (subscription, subscriptionError) = SubscriptionOf(await billing.GetSubscriptionAsync(cancellationToken));
        var (usage, usageError) = scope.ProjectId is { Length: > 0 } projectId
            ? UsageOf(await billing.GetProjectUsageAsync(projectId, cancellationToken))
            : (null, null);
        var model = new BillingTabModel(
            scope.ProjectId,
            plans,
            plansError,
            subscription,
            subscriptionError,
            usage,
            usageError,
            options.StripeEnabled,
            ConsoleActions.LiveLabel(trigger, now));
        await DashboardResponses.PatchTabAsync<BillingTab>(writer, DashboardResponses.Parameters((nameof(BillingTab.Model), model)), cancellationToken);
    }

    public static Uri BillingPageUri(DashboardOptions options, string? projectId, string? checkout)
    {
        ArgumentNullException.ThrowIfNull(options);
        var query = new List<string>(2);
        if (checkout is { Length: > 0 })
        {
            query.Add($"checkout={Uri.EscapeDataString(checkout)}");
        }

        if (projectId is { Length: > 0 })
        {
            query.Add($"{DashboardTabScopes.ProjectQuery}={Uri.EscapeDataString(projectId)}");
        }

        var path = query.Count > 0 ? $"/app/billing?{string.Join('&', query)}" : "/app/billing";
        return new Uri(options.PublicUri, path);
    }

    public static string StatusTone(string status) =>
        StatusTones.TryGetValue(status, out var tone) ? tone : DashboardTones.Muted;

    public static bool IsNotConfigured(DashboardError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code is ApiErrorCodes.BillingNotConfigured or ApiErrorCodes.PlanNotPurchasable or "no_billing_customer";
    }

    private static (IReadOnlyList<BillingPlan> Items, DashboardError? Error) PlansOf(ListBillingPlansOutcome outcome) => outcome switch
    {
        IReadOnlyList<BillingPlan> items => ([.. items.OrderBy(static plan => plan.MonthlyPriceCents)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static (BillingSubscription? Subscription, DashboardError? Error) SubscriptionOf(GetSubscriptionOutcome outcome) => outcome switch
    {
        BillingSubscription subscription => (subscription, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (ProjectUsage? Usage, DashboardError? Error) UsageOf(GetProjectUsageOutcome outcome) => outcome switch
    {
        ProjectUsage usage => (usage, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };
}
