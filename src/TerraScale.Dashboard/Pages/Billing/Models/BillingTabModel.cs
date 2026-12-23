using System.Globalization;
using TerraScale.Dashboard.Pages.Admin.Models;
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
    string? HintUrl = null,
    string? HintLink = null);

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
    public IReadOnlyList<PaymentProviderInfo> Providers { get; init; } = [];

    public DateTimeOffset NowUtc { get; init; }

    public bool CanChangeProjectPlan { get; init; }

    public ProjectPlanOverrideInfo? ProjectPlanOverride { get; init; }

    public IReadOnlyList<ProjectPlanChoice> PlanChoices { get; init; } = [];

    public bool ProjectPlanAssigned => ProjectPlanOverride is not null || Project?.Usage.PlanOverride == true;

    public string ProjectPlanSlug =>
        ProjectPlanOverride?.PlanSlug ?? Project?.Usage.EffectivePlanSlug ?? Project?.Usage.PlanSlug ?? EffectiveSlug;

    public string ProjectPlanName => ProjectPlanOverride?.PlanName ?? NameOf(ProjectPlanSlug);

    public string ProjectPlanSelection => ProjectPlanAssigned ? ProjectPlanSlug : ProjectPlanChoices.Inherit;

    public string ProjectPlanUrl => BillingRoutes.ProjectPlanUrl(ProjectId);

    public BillingCycleProgress CycleProgress => BillingForecastCalculator.ComputeCycle(this);

    public BillingCycleProgress LimitMonth => BillingForecastCalculator.ComputeLimitMonth(this);

    public string LimitPeriodText => BillingForecastCalculator.LimitPeriodText(this);

    public string? PaidPeriodText => BillingForecastCalculator.PaidPeriodText(this);

    public BillingForecast Forecast => BillingForecastCalculator.ComputeForecast(this);

    public string ActiveProvider => Subscription?.Provider is { Length: > 0 } provider ? provider : "stripe";

    public bool IsPlatformOwnerAccount =>
        string.Equals(EffectiveSlug, BillingRoutes.PlatformSlug, StringComparison.Ordinal)
        || string.Equals(SubscribedSlug, BillingRoutes.PlatformSlug, StringComparison.Ordinal)
        || string.Equals(ActiveProvider, BillingRoutes.PlatformSlug, StringComparison.Ordinal);

    public string ProviderName => ProviderDisplayName(ActiveProvider);

    public bool IsPrepaidPass => ActiveProvider is "infinitepay" or "mercadopago";

    public string? ActivePlanPriceLabel =>
        IsPrepaidPass && Providers.FirstOrDefault(p => string.Equals(p.Id, ActiveProvider, StringComparison.Ordinal)) is { } provider
            ? ProviderPriceLabel(provider, SubscribedSlug)
            : null;

    public bool SupportsPortal => !IsPlatformOwnerAccount && (Subscription?.SupportsPortal ?? !IsPrepaidPass);

    public bool SupportsGuardrails =>
        Account is { EffectivePlanSlug: "pro" } pro && (pro.RequestBudget is not null || pro.StorageBudget is not null);

    public SpendingCapNotice? CapNotice => SpendingCapNotice.For(this);

    public bool AnyProviderEnabled => StripeEnabled || Providers.Count > 0;

    public IReadOnlyList<PaymentProviderInfo> ProvidersFor(string planSlug) =>
        [.. Providers.Where(provider => provider.PlanSlugs.Contains(planSlug, StringComparer.Ordinal))];

    public static string ProviderDisplayName(string? provider) =>
        provider switch
        {
            "polar" => "Polar",
            "infinitepay" => "InfinitePay (Pix)",
            "mercadopago" => "Mercado Pago",
            "platform" => "Platform owner",
            _ => "Stripe",
        };

    public static string ProviderOptionLabel(PaymentProviderInfo provider, string planSlug)
    {
        if (provider.PlanPricesCents is { } prices && prices.TryGetValue(planSlug, out var cents))
        {
            var amount = (cents / 100m).ToString("F2", CultureInfo.InvariantCulture).Replace('.', ',');
            return provider.Id switch
            {
                "infinitepay" => $"Pix · InfinitePay (R$ {amount} / 30d)",
                "mercadopago" => $"Pix & Card · Mercado Pago (R$ {amount} / 30d)",
                _ => $"{provider.Name} ({provider.Currency.ToUpperInvariant()} {amount})",
            };
        }

        return provider.Id switch
        {
            "stripe" => "Card · Stripe (monthly)",
            "polar" => "Global MoR · Polar (monthly)",
            _ => provider.Name,
        };
    }

    public string? ProviderPriceLabel(PaymentProviderInfo provider, string planSlug)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (planSlug is not { Length: > 0 } || !provider.PlanSlugs.Contains(planSlug, StringComparer.Ordinal))
        {
            return null;
        }

        var cadence = provider.SupportsRecurring ? "/ mo" : "/ 30d";
        if (provider.PlanPricesCents is { } prices && prices.TryGetValue(planSlug, out var providerCents))
        {
            return FormatProviderPrice(providerCents, provider.Currency, cadence);
        }

        if (PlanOf(planSlug) is { } plan)
        {
            var currency = plan.Currency is { Length: > 0 } planCurrency ? planCurrency : provider.Currency;
            return FormatProviderPrice(plan.MonthlyPriceCents, currency, cadence);
        }

        return null;
    }

    private static string FormatProviderPrice(long cents, string currency, string cadence)
    {
        if (string.Equals(currency, "brl", StringComparison.OrdinalIgnoreCase))
        {
            var brl = (cents / 100m).ToString("F2", CultureInfo.InvariantCulture).Replace('.', ',');
            return $"R$ {brl} {cadence}";
        }

        var amount = (cents / 100m).ToString(cents % 100 == 0 ? "0" : "0.00", CultureInfo.InvariantCulture);
        if (string.Equals(currency, "usd", StringComparison.OrdinalIgnoreCase))
        {
            return $"${amount} {cadence}";
        }

        return $"{currency.ToUpperInvariant()} {amount} {cadence}";
    }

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

    public string PortalAction => PaymentPending ? $"Finish payment in {ProviderName}"
        : Paused ? $"Manage subscription in {ProviderName}"
        : $"Update payment method in {ProviderName}";

    public IReadOnlyList<BillingPlan> SelfServePlans =>
        [.. Plans.Where(static plan => !string.Equals(plan.Slug, "enterprise", StringComparison.Ordinal)
            && !string.Equals(plan.Slug, "scale", StringComparison.Ordinal))];

    public BillingPlan? EnterprisePlan => PlanOf("enterprise");

    public string? RecommendedSlug
    {
        get
        {
            if (IsPlatformOwnerAccount || HasLiveSubscription)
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

    private bool HasPortalCustomer =>
        HasStripeCustomer || (HasLiveSubscription && string.Equals(ActiveProvider, "polar", StringComparison.Ordinal));

    public bool CanOpenPortal => PortalState is PortalAvailable;

    private bool SharedCustomer => Subscription?.CheckoutBlockedReason == BillingFailures.SharedCustomerCode;

    public BillingPortalState PortalState =>
        IsPlatformOwnerAccount || !AnyProviderEnabled || !SupportsPortal ? new PortalUnavailable()
        : SubscriptionError is not null ? new PortalUnknown()
        : SharedCustomer ? new PortalSharedCustomer()
        : !HasPortalCustomer ? new PortalNoCustomer()
        : new PortalAvailable();

    public string? PortalBlocked => PortalState switch
    {
        PortalUnavailable when IsPlatformOwnerAccount => "The platform owner account has unrestricted access without billing or an external payment provider.",
        PortalUnavailable when IsPrepaidPass => $"{ProviderName} passes are prepaid for 30 days, never auto-renew, and do not use an external billing portal.",
        PortalUnavailable => BillingRoutes.StripeMissing,
        PortalUnknown => "Your subscription details couldn’t be loaded. Retry to manage billing.",
        PortalSharedCustomer => "Contact support to resolve the shared billing customer before managing billing.",
        PortalNoCustomer => "Invoices and payment methods appear after your first subscription checkout.",
        PortalAvailable => null,
    };

    public string BillingAccountText => PortalState switch
    {
        PortalUnavailable when IsPlatformOwnerAccount => "No billing required",
        PortalUnavailable when IsPrepaidPass => $"Prepaid via {ProviderName}",
        PortalUnavailable => "Unavailable",
        PortalUnknown => "Couldn’t load",
        PortalSharedCustomer => "Needs support",
        PortalNoCustomer => "Created at first checkout",
        PortalAvailable => $"Linked to {ProviderName}",
    };

    public BillingPlan? UpgradePlan => RecommendedSlug is { } slug && PlanOf(slug) is { } plan && Card(plan).Action == BillingPlanAction.Checkout ? plan : null;

    public string PageUrl => DashboardTabs.PageUrl(BillingRoutes.Key, ProjectId);

    public string CheckoutUrl => BillingRoutes.CheckoutUrl(ProjectId);

    public string PortalUrl => BillingRoutes.PortalUrl(ProjectId);

    public string AccountUrl => DashboardTabs.PageUrl(BillingRoutes.AccountKey, ProjectId);

    public static string AdminUrl => DashboardTabs.PageUrl(DashboardTabs.AdminKey, null);

    public string UsageUrl => DashboardTabs.PageUrl(BillingRoutes.UsageKey, ProjectId);

    public string SubscribedName => Subscription?.PlanName ?? NameOf(SubscribedSlug);

    public string EffectiveName => NameOf(EffectiveSlug);

    public string NameOf(string slug) => PlanOf(slug)?.Name ?? BillingRoutes.Title(slug);

    public BillingPlan? PlanOf(string slug) => Plans.FirstOrDefault(plan => string.Equals(plan.Slug, slug, StringComparison.Ordinal));

    public BillingPlanCard Card(BillingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (IsPlatformOwnerAccount)
        {
            return new BillingPlanCard(plan, null, DashboardTones.Muted, BillingPlanAction.None, "Included", null);
        }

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
            if (!SupportsPortal)
            {
                return new BillingPlanCard(
                    plan,
                    badge,
                    tone,
                    BillingPlanAction.None,
                    "Active prepaid pass",
                    "Your prepaid pass runs until the end of its 30-day period and will not auto-renew.");
            }

            var portal = subscribed ? PortalAction
                : plan.MonthlyPriceCents == 0 ? $"Cancel subscription in {ProviderName}"
                : $"Change plan in {ProviderName}";
            var (portalHintUrl, portalHintLink) = PortalState switch
            {
                PortalUnknown => (PageUrl, "Retry"),
                PortalUnavailable or PortalSharedCustomer => (DashboardUrls.Support, "Contact support"),
                PortalAvailable or PortalNoCustomer => ((string?)null, (string?)null),
            };
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.Portal, portal, PortalBlocked, portalHintUrl, portalHintLink);
        }

        if (plan.MonthlyPriceCents == 0)
        {
            return new BillingPlanCard(plan, badge, tone, BillingPlanAction.None, "Included", null);
        }

        var providers = ProvidersFor(plan.Slug);
        var hasProviderForPlan = providers.Count > 0;
        var verifyEmail = AnyProviderEnabled && (!EmailVerified || Subscription?.CheckoutBlockedReason == ApiErrorCodes.EmailUnverified);
        var (hint, hintUrl, hintLink) = SubscriptionError is not null
            ? ("Your subscription details could not be loaded. Refresh before changing plans.", PageUrl, "Retry")
            : verifyEmail
                ? ("Verify your email address before upgrading so receipts and payment alerts reach you.", AccountUrl, "Open account settings")
            : !AnyProviderEnabled || SharedCustomer
                ? (PortalBlocked, DashboardUrls.Support, "Contact support")
            : Subscription?.CheckoutBlockedReason == ApiErrorCodes.SubscriptionExists
                ? ($"Manage your existing plan in {ProviderName} before starting a new checkout.", PageUrl, "Refresh billing")
            : Subscription?.CheckoutBlocked == true
                ? ("Billing checkout is currently unavailable for this account. Try again later or contact support.", DashboardUrls.Support, "Contact support")
            : plan.Slug == "scale" || !hasProviderForPlan
                ? ("Checkout is currently unavailable for this plan. Contact support for help upgrading.", DashboardUrls.Support, "Contact support")
            : ((string?)null, (string?)null, (string?)null);
        return new BillingPlanCard(plan, badge, tone, BillingPlanAction.Checkout, $"Upgrade to {plan.Name}", hint, hintUrl, hintLink);
    }
}
