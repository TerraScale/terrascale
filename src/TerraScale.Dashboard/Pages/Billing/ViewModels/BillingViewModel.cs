using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.ViewModels;

public sealed class BillingViewModel(DashboardOptions options, TimeProvider timeProvider)
{
    public async ValueTask<BillingTabModel> LoadAsync(
        TerraScaleClient sdk,
        string? projectId,
        string? checkout,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var billing = sdk.Billing;
        var plansTask = billing.ListPlansAsync(cancellationToken);
        var subscriptionTask = billing.GetSubscriptionAsync(cancellationToken);
        var usageTask = projectId is { Length: > 0 }
            ? billing.GetProjectUsageAsync(projectId, cancellationToken)
            : null;
        await Task.WhenAll(plansTask, subscriptionTask);
        var (plans, plansError) = PlansOf(await plansTask);
        var (subscription, subscriptionError) = SubscriptionOf(await subscriptionTask);
        var (usage, usageError) = usageTask is null ? (null, null) : UsageOf(await usageTask);
        return new BillingTabModel(
            projectId,
            plans,
            plansError,
            subscription,
            subscriptionError,
            usage,
            usageError,
            options.StripeEnabled,
            checkout,
            ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
    }

    public async ValueTask<BillingCommandOutcome> CreateCheckoutAsync(
        TerraScaleClient sdk,
        string? projectId,
        CreateCheckoutInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.PlanSlug.Length is 0 or > 64)
        {
            return new BillingValidationFailed("Plan required", "Choose a plan to upgrade to.");
        }

        var outcome = await sdk.Billing.CreateCheckoutAsync(
            input.PlanSlug,
            BillingRoutes.BillingPageUri(input.RequestBase, options.PublicUri, projectId, BillingRoutes.CheckoutSuccess),
            BillingRoutes.BillingPageUri(input.RequestBase, options.PublicUri, projectId, BillingRoutes.CheckoutCanceled),
            cancellationToken);
        return outcome switch
        {
            CheckoutSession session => RedirectOrBlock(session.Url, "Stripe checkout"),
            ApiFailure failure => MapFailure(
                failure,
                "Checkout unavailable",
                "Stripe checkout is not available on this deployment yet."),
        };
    }

    public async ValueTask<BillingCommandOutcome> CreatePortalSessionAsync(
        TerraScaleClient sdk,
        string? projectId,
        Uri? requestBase,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var outcome = await sdk.Billing.CreatePortalSessionAsync(
            BillingRoutes.BillingPageUri(requestBase, options.PublicUri, projectId, null),
            cancellationToken);
        return outcome switch
        {
            BillingPortalSession portal => RedirectOrBlock(portal.Url, "Stripe billing portal"),
            ApiFailure failure => MapFailure(
                failure,
                "Billing portal unavailable",
                "The Stripe billing portal is not available yet."),
        };
    }

    private static BillingCommandOutcome RedirectOrBlock(string? url, string destination) =>
        url is { Length: > 0 } safeUrl && BillingRoutes.IsSafeRedirect(safeUrl)
            ? new BillingRedirected(safeUrl)
            : new BillingRedirectBlocked(destination);

    private static BillingCommandOutcome MapFailure(ApiFailure failure, string unavailableTitle, string unavailablePrefix)
    {
        var error = DashboardErrorMapper.Map(failure);
        return BillingRoutes.IsNotConfigured(error)
            ? new BillingUnavailable(unavailableTitle, $"{unavailablePrefix} {error.Message}")
            : new BillingApiFailed(error);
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
