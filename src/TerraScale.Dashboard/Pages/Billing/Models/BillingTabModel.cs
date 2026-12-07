using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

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

    public string CheckoutUrl => ConsoleActions.Url(BillingRoutes.Key, "checkout", ProjectId);

    public string PortalUrl => ConsoleActions.Url(BillingRoutes.Key, "portal", ProjectId);

    public string CurrentSlug => Subscription?.PlanSlug ?? Usage?.PlanSlug ?? BillingRoutes.FreeSlug;

    public bool HasStripeCustomer => Subscription?.StripeCustomerId is { Length: > 0 };

    public BillingPlan? CurrentPlan => Plans.FirstOrDefault(plan => string.Equals(plan.Slug, CurrentSlug, StringComparison.Ordinal));
}
