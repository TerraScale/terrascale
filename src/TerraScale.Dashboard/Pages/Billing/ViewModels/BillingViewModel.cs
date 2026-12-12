using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.ViewModels;

public sealed class BillingViewModel(DashboardOptions options, TimeProvider timeProvider)
{
    public async ValueTask<BillingTabModel> LoadAsync(
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var billing = scope.Client.Billing;
        var plansTask = billing.ListPlansAsync(cancellationToken);
        var subscriptionTask = billing.GetSubscriptionAsync(cancellationToken);
        var accountTask = billing.GetAccountUsageAsync(cancellationToken);
        await Task.WhenAll(plansTask, subscriptionTask, accountTask);
        var (plans, plansError) = PlansOf(await plansTask);
        var (subscription, subscriptionError) = SubscriptionOf(await subscriptionTask);
        var (account, accountError) = AccountOf(await accountTask);
        var (project, projectError) = await ProjectOfAsync(billing, scope.ProjectId, account, cancellationToken);
        return new BillingTabModel(
            scope.ProjectId,
            plans,
            plansError,
            subscription,
            subscriptionError,
            account,
            accountError,
            project,
            projectError,
            options.StripeEnabled,
            scope.User.Info.EmailVerified,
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
        if (error.Code == "billing_customer_shared")
        {
            return new BillingUnavailable(unavailableTitle, "Contact TerraScale support to resolve a billing account conflict.");
        }

        if (error.Code == "subscription_exists")
        {
            return new BillingUnavailable("Subscription already exists", "Reload billing to review your subscription and manage payments in Stripe.");
        }

        return BillingRoutes.IsNotConfigured(error)
            ? new BillingUnavailable(unavailableTitle, $"{unavailablePrefix} {error.Message}")
            : new BillingApiFailed(error);
    }

    private static (IReadOnlyList<BillingPlan> Items, DashboardError? Error) PlansOf(ListBillingPlansOutcome outcome) => outcome switch
    {
        IReadOnlyList<BillingPlan> items => ([.. items.OrderBy(static plan => plan.MonthlyPriceCents)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with { Title = "Plans unavailable" }),
    };

    private static (BillingSubscription? Subscription, DashboardError? Error) SubscriptionOf(GetSubscriptionOutcome outcome) => outcome switch
    {
        BillingSubscription subscription => (subscription, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Subscription unavailable" }),
    };

    private static (AccountUsage? Usage, DashboardError? Error) AccountOf(GetAccountUsageOutcome outcome) => outcome switch
    {
        AccountUsage usage => (usage, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Account usage unavailable" }),
    };

    private static async ValueTask<(BillingProjectUsage? Usage, DashboardError? Error)> ProjectOfAsync(
        BillingClient billing,
        string? projectId,
        AccountUsage? account,
        CancellationToken cancellationToken)
    {
        if (projectId is not { Length: > 0 } || account is null)
        {
            return (null, null);
        }

        if (account.Items.FirstOrDefault(item => string.Equals(item.ProjectId, projectId, StringComparison.Ordinal)) is { } owned)
        {
            return (new BillingProjectUsage(owned, true), null);
        }

        return await billing.GetProjectUsageAsync(projectId, cancellationToken) switch
        {
            ProjectUsage shared => (new BillingProjectUsage(shared, false), null),
            ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Project usage unavailable" }),
        };
    }
}
