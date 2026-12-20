using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Setup.Models;

public enum SetupPlanAction
{
    Start,
    Checkout,
    Continue,
    Billing,
    Sales,
    Unavailable,
}

public sealed record SetupPlanOption(
    BillingPlan Plan,
    SetupPlanAction Action,
    string ActionLabel,
    string? Badge,
    string BadgeTone,
    string? Hint,
    bool Selected,
    string? HintUrl = null,
    string? HintLink = null);

public sealed record SetupRegionOption(string Code, string Name, string Country, bool Available, bool Local, bool Selected);

public sealed record SetupStepState(SetupStep Step, int Number, string Title, string? Summary, bool Done, bool Reachable, string Url);

public sealed record SetupModel(
    SetupStep Step,
    IReadOnlyList<BillingPlan> Plans,
    DashboardError? PlansError,
    BillingSubscription? Subscription,
    DashboardError? SubscriptionError,
    AccountUsage? Usage,
    DashboardError? UsageError,
    string? ChosenPlan,
    string? Checkout,
    ProjectInfo? Project,
    DashboardError? ProjectsError,
    int SharedProjects,
    DatabaseInfo? Database,
    DashboardError? DatabaseError,
    IReadOnlyList<SetupRegionOption> Regions,
    DashboardError? RegionsError,
    bool StripeEnabled,
    bool EmailVerified,
    bool PlatformOwner)
{
    public IReadOnlyList<PaymentProviderInfo> Providers { get; init; } = [];

    public IReadOnlyList<PaymentProviderInfo> ProvidersFor(string planSlug) =>
        [.. Providers.Where(provider => provider.PlanSlugs.Contains(planSlug, StringComparer.Ordinal))];

    public bool AnyProviderEnabled => StripeEnabled || Providers.Count > 0;
    public string? ProjectId => Project?.Id;

    public string EffectivePlanSlug => Usage?.EffectivePlanSlug
        ?? (Subscription is { } subscription && BillingRoutes.GrantsPlan(subscription.Status) && subscription.StripeSubscriptionId is { Length: > 0 }
            ? subscription.PlanSlug
            : SetupRoutes.FreeSlug);

    public string EffectivePlanName => NameOf(EffectivePlanSlug);

    public bool HasLiveSubscription => Subscription?.StripeSubscriptionId is { Length: > 0 };

    public bool PaidVerified =>
        HasLiveSubscription
        && Subscription is { } subscription
        && BillingRoutes.GrantsPlan(subscription.Status)
        && !string.Equals(subscription.PlanSlug, SetupRoutes.FreeSlug, StringComparison.Ordinal)
        && string.Equals(EffectivePlanSlug, subscription.PlanSlug, StringComparison.Ordinal);

    public string SelectedPlan =>
        PaidVerified ? Subscription!.PlanSlug
        : ChosenPlan is { } chosen && (PlanOf(chosen) is not null || PlansError is not null) ? chosen
        : EffectivePlanSlug;

    public string SelectedPlanName => NameOf(SelectedPlan);

    public bool SelectedIsPaid =>
        (PlanOf(SelectedPlan) is { } plan
            ? plan.MonthlyPriceCents > 0
            : !string.Equals(SelectedPlan, SetupRoutes.FreeSlug, StringComparison.Ordinal))
        && SelectedPlan != SetupRoutes.EnterpriseSlug;

    public bool AwaitingPayment =>
        Checkout == SetupRoutes.CheckoutSuccess
        && (!SubscriptionStalled || (PaymentIncomplete && PaidPending))
        && !(HasLiveSubscription && string.Equals(Subscription!.Status, "incomplete_expired", StringComparison.Ordinal))
        && SelectedIsPaid
        && !string.Equals(EffectivePlanSlug, SelectedPlan, StringComparison.Ordinal);

    public bool PaymentIncomplete => HasLiveSubscription && BillingRoutes.IsPaymentPending(Subscription!.Status);

    public bool SubscriptionStalled => HasLiveSubscription && Subscription!.Status is "incomplete" or "unpaid" or "paused";

    public bool GrantsPaid =>
        HasLiveSubscription
        && BillingRoutes.GrantsPlan(Subscription!.Status)
        && !string.Equals(Subscription.PlanSlug, SetupRoutes.FreeSlug, StringComparison.Ordinal);

    private bool CarriesCheckout => Checkout == SetupRoutes.CheckoutSuccess && AwaitingPayment;

    public bool EntitlementPending =>
        Checkout != SetupRoutes.CheckoutCanceled
        && SelectedIsPaid
        && !string.Equals(EffectivePlanSlug, SelectedPlan, StringComparison.Ordinal)
        && (AwaitingPayment || PaidPending);

    public bool PaidPending =>
        HasLiveSubscription
        && string.Equals(Subscription!.PlanSlug, SelectedPlan, StringComparison.Ordinal)
        && (BillingRoutes.GrantsPlan(Subscription.Status) || PaymentIncomplete);

    public bool PlanDone =>
        PaidVerified
        || Project is not null
        || ChosenPlan is not null && (!SelectedIsPaid || AwaitingPayment || (!SubscriptionStalled && PaidPending));

    public bool ProjectDone => Project is not null;

    public bool DatabaseDone => Database is not null;

    public int? MaxRegions => Usage?.Limits.MaxRegionsPerDatabase
        ?? PlanOf(EffectivePlanSlug)?.Limits.MaxRegionsPerDatabase;

    public bool SingleRegion => MaxRegions is 1;

    public IReadOnlyList<SetupRegionOption> AvailableRegions => [.. Regions.Where(static region => region.Available)];

    public int StepNumber => (int)Step + 1;

    public const int StepCount = 4;

    public IReadOnlyList<SetupStepState> Steps =>
    [
        new(SetupStep.Plan, 1, "Choose a plan", PlanDone ? (SubscriptionStalled ? EffectivePlanName : SelectedPlanName) : null, PlanDone, true, UrlFor(SetupStep.Plan)),
        new(SetupStep.Project, 2, "Create your project", Project?.Name, ProjectDone, PlanDone, UrlFor(SetupStep.Project)),
        new(SetupStep.Database, 3, "Create a database", Database is { } database ? $"{database.Name} · {RegionCodes(database.Regions)}" : null, DatabaseDone, ProjectDone, UrlFor(SetupStep.Database)),
        new(SetupStep.Review, 4, "Review and start", null, DatabaseDone && Step == SetupStep.Review, DatabaseDone, UrlFor(SetupStep.Review)),
    ];

    public string UrlFor(SetupStep step) =>
        SetupRoutes.PageUrl(
            step,
            ProjectId,
            step == SetupStep.Plan && !CarriesCheckout ? null : ChosenPlan,
            step == SetupStep.Review ? Database?.Name : null,
            CarriesCheckout ? SetupRoutes.CheckoutSuccess : null);

    public static string ProjectActionUrl => SetupRoutes.ActionUrl("project", null);

    public string DatabaseActionUrl => SetupRoutes.ActionUrl("database", ProjectId);

    public string PollUrl => DashboardTabs.FragmentUrl(SetupRoutes.Key, null)
        + $"?{SetupRoutes.StepQuery}=plan&{SetupRoutes.PlanQuery}={Uri.EscapeDataString(SelectedPlan)}&{SetupRoutes.CheckoutQuery}={SetupRoutes.CheckoutSuccess}";

    public string OverviewUrl => DashboardTabs.PageUrl(DashboardTabs.DefaultKey, ProjectId);

    public string DatabaseUrl => Database is { } database && ProjectId is { } projectId
        ? DatabasesRoutes.SelectUrl(projectId, database.Name)
        : DashboardTabs.PageUrl(DashboardTabs.DatabasesKey, ProjectId);

    public string DocumentsUrl => Database is { } database && ProjectId is { } projectId
        ? WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl("explorer", projectId), (DatabasesRoutes.DatabaseField, database.Name))
        : DashboardTabs.PageUrl("explorer", ProjectId);

    public string KeysUrl => DashboardTabs.PageUrl("keys", ProjectId) + "#keys-api-form";

    public string ConnectUrl => DashboardTabs.PageUrl(DashboardTabs.DefaultKey, ProjectId) + DashboardTabs.ConnectAnchor;

    public string BillingUrl => DashboardTabs.PageUrl("billing", ProjectId);

    public string AccountUrl => DashboardTabs.PageUrl("account", ProjectId);

    public string NameOf(string slug) => PlanOf(slug)?.Name ?? BillingRoutes.Title(slug);

    public BillingPlan? PlanOf(string slug) =>
        Plans.FirstOrDefault(plan => string.Equals(plan.Slug, slug, StringComparison.Ordinal));

    public IReadOnlyList<SetupPlanOption> SelfServeOptions =>
        [.. Plans.Where(static plan => plan.Slug != SetupRoutes.EnterpriseSlug).Select(Option)];

    public BillingPlan? EnterprisePlan => PlanOf(SetupRoutes.EnterpriseSlug);

    public static string RegionCodes(IReadOnlyList<string> regions) =>
        regions.Count == 0 ? "default region" : string.Join(", ", regions.Select(static region => region.ToUpperInvariant()));

    private SetupPlanOption Option(BillingPlan plan)
    {
        var selected = string.Equals(plan.Slug, SelectedPlan, StringComparison.Ordinal) && (PlanDone || SubscriptionStalled || Checkout == SetupRoutes.CheckoutCanceled);
        var effective = string.Equals(plan.Slug, EffectivePlanSlug, StringComparison.Ordinal);
        if (plan.MonthlyPriceCents == 0)
        {
            return GrantsPaid
                ? new(plan, SetupPlanAction.Billing, "Manage in Billing", null, DashboardTones.Muted, "You already have a paid subscription. Change or cancel it in Billing.", selected)
                : new(plan, SetupPlanAction.Start, effective && Project is not null ? "Continue on Free" : "Start free", effective && Project is not null ? "Current plan" : null, DashboardTones.Ok, null, selected);
        }

        if (PaymentIncomplete)
        {
            return new(plan, SetupPlanAction.Billing, "Finish payment in Billing", null, DashboardTones.Muted, "Stripe is still waiting for your first payment. Finish or cancel it in Billing before choosing another plan.", selected);
        }

        if (HasLiveSubscription)
        {
            if (string.Equals(Subscription!.PlanSlug, plan.Slug, StringComparison.Ordinal))
            {
                var pastDue = PaidVerified && string.Equals(Subscription.Status, "past_due", StringComparison.Ordinal);
                return new(
                    plan,
                    PaidVerified ? SetupPlanAction.Continue : SetupPlanAction.Billing,
                    PaidVerified ? $"Continue with {plan.Name}" : "Finish payment in Billing",
                    BillingRoutes.StatusText(Subscription.Status),
                    BillingRoutes.StatusTone(Subscription.Status),
                    pastDue ? "Paid limits stay active while Stripe retries payment. Update your payment method in Billing." : null,
                    selected,
                    pastDue ? BillingUrl : null,
                    pastDue ? "Open Billing" : null);
            }

            return new(plan, SetupPlanAction.Billing, "Change plan in Billing", null, DashboardTones.Muted, "Plan changes for an existing subscription happen in the Stripe billing portal.", selected);
        }

        if (Subscription?.CheckoutBlockedReason == ApiErrorCodes.SubscriptionExists)
        {
            return new(plan, SetupPlanAction.Billing, "Manage in Billing", null, DashboardTones.Muted, "This account already has an active subscription. Open Billing to manage or change plans.", selected);
        }

        var hasProviderForPlan = ProvidersFor(plan.Slug).Count > 0;
        var unavailable = !AnyProviderEnabled ? BillingRoutes.StripeMissing
            : SubscriptionError is not null ? "Your subscription could not be checked. Retry before starting checkout."
            : Subscription?.CheckoutBlockedReason == BillingFailures.SharedCustomerCode ? "Contact support to resolve a shared billing customer before checkout."
            : Subscription?.CheckoutBlocked == true && Subscription.CheckoutBlockedReason != ApiErrorCodes.EmailUnverified ? "Checkout is currently unavailable for this account."
            : plan.Slug == "scale" || !hasProviderForPlan ? "Checkout is currently unavailable for this plan."
            : null;
        if (unavailable is not null)
        {
            return new(plan, SetupPlanAction.Unavailable, $"Choose {plan.Name}", null, DashboardTones.Muted, unavailable, selected);
        }

        if (!EmailVerified || Subscription?.CheckoutBlockedReason == ApiErrorCodes.EmailUnverified)
        {
            return new(plan, SetupPlanAction.Unavailable, $"Choose {plan.Name}", null, DashboardTones.Muted, "Verify your email before checkout so receipts and payment alerts reach you.", selected, AccountUrl, "Open Account");
        }

        return new(plan, SetupPlanAction.Checkout, $"Continue to checkout", selected && AwaitingPayment ? "Confirming payment" : null, DashboardTones.Info, null, selected);
    }
}
