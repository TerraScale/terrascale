using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public sealed record BillingProjectUsage(ProjectUsage Usage, bool Owned);

public enum BillingPlanAction
{
    None,
    Checkout,
    Portal,
    Sales,
}

public sealed record BillingPlanCard(
    BillingPlan Plan,
    string? Badge,
    string BadgeTone,
    BillingPlanAction Action,
    string Label,
    string? Hint,
    string? HintUrl = null);

public sealed record BillingTabModel(
    string? ProjectId,
    IReadOnlyList<BillingPlan> Plans,
    DashboardError? PlansError,
    BillingSubscription? Subscription,
    DashboardError? SubscriptionError,
    AccountUsage? Account,
    DashboardError? AccountError,
    BillingProjectUsage? Project,
    DashboardError? ProjectError,
    bool StripeEnabled,
    bool EmailVerified,
    string LiveLabel)
{
    public string SubscribedSlug => Subscription?.PlanSlug ?? Account?.PlanSlug ?? BillingRoutes.FreeSlug;

    public string EffectiveSlug =>
        Account?.EffectivePlanSlug
        ?? (Subscription is { } subscription && BillingRoutes.GrantsPlan(subscription.Status) ? subscription.PlanSlug : BillingRoutes.FreeSlug);

    public string Status => Subscription?.Status ?? Account?.SubscriptionStatus ?? BillingRoutes.ActiveStatus;

    public bool Suspended => !string.Equals(SubscribedSlug, EffectiveSlug, StringComparison.Ordinal);

    public bool IsPastDue => BillingRoutes.IsPastDue(Status);

    public bool PaymentPending => Suspended && BillingRoutes.IsPaymentPending(Status);

    public IReadOnlyList<BillingPlan> SelfServePlans =>
        [.. Plans.Where(static plan => !string.Equals(plan.Slug, "enterprise", StringComparison.Ordinal))];

    public BillingPlan? EnterprisePlan => PlanOf("enterprise");

    public string? RecommendedSlug
    {
        get
        {
            if (HasLiveSubscription)
            {
                return null;
            }

            var currentPrice = PlanOf(SubscribedSlug)?.MonthlyPriceCents ?? 0L;
            foreach (var plan in SelfServePlans)
            {
                if (plan.MonthlyPriceCents > currentPrice)
                {
                    return plan.Slug;
                }
            }

            return null;
        }
    }

    public bool HasLiveSubscription => Subscription?.StripeSubscriptionId is { Length: > 0 };

    public bool HasStripeCustomer => Subscription?.StripeCustomerId is { Length: > 0 };

    public bool CanOpenPortal => PortalBlocked is null;

    public string? PortalBlocked =>
        !StripeEnabled ? BillingRoutes.StripeMissing
        : !HasStripeCustomer ? "The Stripe billing portal opens after your first checkout."
        : null;

    public string CheckoutUrl => ConsoleActions.Url(BillingRoutes.Key, "checkout", ProjectId);

    public string BudgetUrl => ConsoleActions.Url(BillingRoutes.Key, "request-budget", ProjectId);

    public string PortalUrl => ConsoleActions.Url(BillingRoutes.Key, "portal", ProjectId);

    public string AccountUrl => DashboardTabs.PageUrl(BillingRoutes.AccountKey, ProjectId);

    public string SubscribedName => Subscription?.PlanName ?? NameOf(SubscribedSlug);

    public string EffectiveName => NameOf(EffectiveSlug);

    public string NameOf(string slug) => PlanOf(slug)?.Name ?? BillingRoutes.Title(slug);

    public BillingPlan? PlanOf(string slug) => Plans.FirstOrDefault(plan => string.Equals(plan.Slug, slug, StringComparison.Ordinal));

    public BillingPlanCard Card(BillingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var subscribed = string.Equals(plan.Slug, SubscribedSlug, StringComparison.Ordinal);
        var effective = string.Equals(plan.Slug, EffectiveSlug, StringComparison.Ordinal);
        var (badge, tone) = (subscribed, effective) switch
        {
            (true, true) => ("Current plan", DashboardTones.Ok),
            (false, true) => ("Limits in effect now", DashboardTones.Warn),
            (true, false) => (PaymentPending ? "Subscribed · payment not finished" : "Subscribed · payment failed", DashboardTones.Danger),
            (false, false) => ((string?)null, DashboardTones.Muted),
        };
        if (subscribed && effective)
        {
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.None, "Your plan", null);
        }

        if (plan.Slug == "enterprise")
        {
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.Sales, "Contact sales", null);
        }

        if (HasLiveSubscription)
        {
            var portal = subscribed ? (PaymentPending ? "Finish payment in Stripe" : "Update payment method in Stripe")
                : plan.MonthlyPriceCents == 0 ? "Cancel subscription in Stripe"
                : "Change plan in Stripe";
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.Portal, portal, PortalBlocked);
        }

        if (plan.MonthlyPriceCents == 0)
        {
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.None, "Included", null);
        }

        var label = $"Upgrade to {plan.Name}";
        return !StripeEnabled ? new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, BillingRoutes.StripeMissing)
            : Subscription?.CheckoutBlocked == true ? new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, Subscription.CheckoutBlockedReason ?? "Billing checkout is currently unavailable for this account.")
            : plan.Slug != "hobby" && plan.StripePriceId is not { Length: > 0 } ? new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, "Checkout is currently unavailable for this plan.")
            : !EmailVerified ? new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, "Verify your email address before upgrading so receipts and payment alerts reach you.", AccountUrl)
            : new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, null);
    }
}
