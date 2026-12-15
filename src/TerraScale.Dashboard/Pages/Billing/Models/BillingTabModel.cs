using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public sealed record BillingProjectUsage(ProjectUsage Usage, bool Owned);

public readonly record struct PortalAvailable;

public readonly record struct PortalNoCustomer;

public readonly record struct PortalUnavailable;

public readonly record struct PortalSharedCustomer;

public readonly record struct PortalUnknown;

public readonly union BillingPortalState(PortalAvailable, PortalNoCustomer, PortalUnavailable, PortalSharedCustomer, PortalUnknown);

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

    public bool PaymentPending => BillingRoutes.IsPaymentPending(Status);

    public bool Paused => Status == "paused";

    public bool Trialing => Status == "trialing";

    public string PortalAction => PaymentPending ? "Finish payment in Stripe"
        : Paused ? "Manage subscription in Stripe"
        : "Update payment method in Stripe";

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

    public bool CanOpenPortal => PortalState is PortalAvailable;

    private bool SharedCustomer => Subscription?.CheckoutBlockedReason == BillingFailures.SharedCustomerCode;

    public BillingPortalState PortalState =>
        !StripeEnabled ? new PortalUnavailable()
        : SubscriptionError is not null ? new PortalUnknown()
        : SharedCustomer ? new PortalSharedCustomer()
        : !HasStripeCustomer ? new PortalNoCustomer()
        : new PortalAvailable();

    public string? PortalBlocked => PortalState switch
    {
        PortalUnavailable => BillingRoutes.StripeMissing,
        PortalUnknown => "Your subscription details couldn’t be loaded. Retry to manage billing.",
        PortalSharedCustomer => "Contact support to resolve the shared Stripe customer before managing billing.",
        PortalNoCustomer => "Invoices and payment methods appear after your first checkout.",
        PortalAvailable => null,
    };

    public string BillingAccountText => PortalState switch
    {
        PortalUnavailable => "Unavailable",
        PortalUnknown => "Couldn’t load",
        PortalSharedCustomer => "Needs support",
        PortalNoCustomer => "Created at first checkout",
        PortalAvailable => "Linked to Stripe",
    };

    public bool SharedProject => Project is { Owned: false };

    public BillingPlan? UpgradePlan => RecommendedSlug is { } slug && PlanOf(slug) is { } plan && Card(plan).Action == BillingPlanAction.Checkout ? plan : null;

    public string PageUrl => DashboardTabs.PageUrl(BillingRoutes.Key, ProjectId);

    public string CheckoutUrl => BillingRoutes.CheckoutUrl(ProjectId);

    public string BudgetUrl => ConsoleActions.Url(BillingRoutes.Key, "request-budget", ProjectId);

    public string StorageBudgetUrl => ConsoleActions.Url(BillingRoutes.Key, "storage-budget", ProjectId);

    public string PortalUrl => BillingRoutes.PortalUrl(ProjectId);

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
            (true, false) => ($"Subscribed · {BillingRoutes.StatusText(Status)}", BillingRoutes.StatusTone(Status)),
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
            var portal = subscribed ? PortalAction
                : plan.MonthlyPriceCents == 0 ? "Cancel subscription in Stripe"
                : "Change plan in Stripe";
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.Portal, portal, PortalBlocked);
        }

        if (plan.MonthlyPriceCents == 0)
        {
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.None, "Included", null);
        }

        var verifyEmail = StripeEnabled && (!EmailVerified || Subscription?.CheckoutBlockedReason == ApiErrorCodes.EmailUnverified);
        var hint = SubscriptionError is not null ? "Your subscription details could not be loaded. Refresh before changing plans."
            : verifyEmail ? "Verify your email address before upgrading so receipts and payment alerts reach you."
            : !StripeEnabled || SharedCustomer ? PortalBlocked
            : Subscription?.CheckoutBlockedReason == ApiErrorCodes.SubscriptionExists ? "Manage your existing subscription in the Stripe billing portal."
            : Subscription?.CheckoutBlocked == true ? "Billing checkout is currently unavailable for this account."
            : plan.Slug == "scale" || plan.Slug != "hobby" && plan.StripePriceId is not { Length: > 0 } ? "Checkout is currently unavailable for this plan."
            : null;
        return new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, $"Upgrade to {plan.Name}", hint, verifyEmail && SubscriptionError is null ? AccountUrl : null);
    }
}
