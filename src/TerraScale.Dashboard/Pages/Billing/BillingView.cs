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
    string? Checkout,
    string LiveLabel)
{
    public bool CanOpenPortal => StripeEnabled && HasStripeCustomer;

    public bool CanCheckout(BillingPlan plan) => StripeEnabled && plan?.StripePriceId is { Length: > 0 };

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
    public const string CheckoutQuery = "checkout";
    public const string CheckoutSuccess = "success";
    public const string CheckoutCanceled = "canceled";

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

    public static string? CheckoutOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var requested = DashboardUrls.Query(context, CheckoutQuery);
        return requested is CheckoutSuccess or CheckoutCanceled ? requested : null;
    }

    public static DatastarResponse Fragment(DashboardTabScope scope, DashboardOptions options, string? checkout, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, options, checkout, null, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardOptions options,
        string? checkout,
        DashboardLiveEvent? trigger,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        var billing = scope.Client.Billing;
        var plansTask = billing.ListPlansAsync(cancellationToken);
        var subscriptionTask = billing.GetSubscriptionAsync(cancellationToken);
        var usageTask = scope.ProjectId is { Length: > 0 } projectId
            ? billing.GetProjectUsageAsync(projectId, cancellationToken)
            : null;
        await Task.WhenAll(plansTask, subscriptionTask);
        var (plans, plansError) = PlansOf(await plansTask);
        var (subscription, subscriptionError) = SubscriptionOf(await subscriptionTask);
        var (usage, usageError) = usageTask is null ? (null, null) : UsageOf(await usageTask);
        var model = new BillingTabModel(
            scope.ProjectId,
            plans,
            plansError,
            subscription,
            subscriptionError,
            usage,
            usageError,
            options.StripeEnabled,
            checkout,
            ConsoleActions.LiveLabel(trigger, now));
        await DashboardResponses.PatchTabAsync<BillingTab>(writer, DashboardResponses.Parameters((nameof(BillingTab.Model), model)), cancellationToken);
    }

    public static Uri BillingPageUri(HttpContext context, DashboardOptions options, string? projectId, string? checkout)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var query = new List<string>(2);
        if (checkout is { Length: > 0 })
        {
            query.Add($"{CheckoutQuery}={Uri.EscapeDataString(checkout)}");
        }

        if (projectId is { Length: > 0 })
        {
            query.Add($"{DashboardTabScopes.ProjectQuery}={Uri.EscapeDataString(projectId)}");
        }

        var path = query.Count > 0 ? $"/app/billing?{string.Join('&', query)}" : "/app/billing";
        return new Uri(RequestBase(context) ?? options.PublicUri, path);
    }

    public static string Limit(long limit, Func<long, string> format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return limit < 0 ? "Unlimited" : format(limit);
    }

    private static Uri? RequestBase(HttpContext context)
    {
        var request = context.Request;
        return request.Host.HasValue
            && request.Scheme is "http" or "https"
            && Uri.TryCreate($"{request.Scheme}://{request.Host.Value}/", UriKind.Absolute, out var root)
            ? root
            : null;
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
