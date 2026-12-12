using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public sealed record BillingProjectUsage(ProjectUsage Usage, bool Owned);

public enum BillingPlanAction
{
    None,
    Checkout,
    Portal,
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

    public bool Suspended => PaymentPending || Paused || Status is "past_due" or "unpaid";

    public bool PaymentPending => BillingRoutes.IsPaymentPending(Status);

    public bool Paused => Status == "paused";

    public string RecoveryLabel => PaymentPending ? "Finish payment in Stripe"
        : Paused ? "Review subscription in Stripe"
        : "Update payment method in Stripe";

    public bool HasLiveSubscription => Subscription?.StripeSubscriptionId is { Length: > 0 };

    public bool HasStripeCustomer => Subscription?.StripeCustomerId is { Length: > 0 };

    public bool CanOpenPortal => PortalBlocked is null;

    public string? PortalBlocked =>
        !StripeEnabled ? BillingRoutes.StripeMissing
        : SubscriptionError is not null ? "Reload billing to check your Stripe connection."
        : !HasStripeCustomer && (Suspended || HasLiveSubscription) ? "The Stripe billing portal is unavailable for this account."
        : !HasStripeCustomer ? "The Stripe billing portal opens after your first checkout."
        : null;

    public string CheckoutUrl => ConsoleActions.Url(BillingRoutes.Key, "checkout", ProjectId);

    public string PortalUrl => ConsoleActions.Url(BillingRoutes.Key, "portal", ProjectId);

    public string AccountUrl => DashboardTabs.PageUrl(BillingRoutes.AccountKey, ProjectId);

    public string SubscribedName => Subscription?.PlanName ?? NameOf(SubscribedSlug);

    public string EffectiveName => NameOf(EffectiveSlug);

    public string NameOf(string slug) => PlanOf(slug)?.Name ?? BillingRoutes.Title(slug);

    public BillingPlan? PlanOf(string slug) => Plans.FirstOrDefault(plan => string.Equals(plan.Slug, slug, StringComparison.Ordinal));

    public BillingPlanCard Card(BillingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (SubscriptionError is not null)
        {
            return new BillingPlanCard(plan, null, DashboardTones.Muted, BillingPlanAction.None, "Subscription unavailable", null);
        }

        var subscribed = string.Equals(plan.Slug, SubscribedSlug, StringComparison.Ordinal);
        var effective = string.Equals(plan.Slug, EffectiveSlug, StringComparison.Ordinal);
        var (badge, tone) = (subscribed, effective) switch
        {
            (true, true) => ("Current plan", DashboardTones.Ok),
            (false, true) => ("Limits in effect now", DashboardTones.Warn),
            (true, false) => (BillingRoutes.StatusText(Status), BillingRoutes.StatusTone(Status)),
            (false, false) => ((string?)null, DashboardTones.Muted),
        };
        if (PaymentPending && !subscribed)
        {
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.None, "Plan changes on hold", null);
        }

        if (subscribed && effective)
        {
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.None, "Your plan", null);
        }

        if (HasLiveSubscription)
        {
            var portal = subscribed ? RecoveryLabel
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
            : plan.StripePriceId is not { Length: > 0 } ? new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, "Stripe checkout is not configured for this plan yet.")
            : !EmailVerified ? new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, "Verify your email address before upgrading so receipts and payment alerts reach you.", AccountUrl)
            : new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, label, null);
    }
}
