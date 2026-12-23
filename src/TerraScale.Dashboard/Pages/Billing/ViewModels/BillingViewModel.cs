using TerraScale.Dashboard.Pages.Admin.Models;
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
        var providersTask = billing.ListProvidersAsync(cancellationToken);
        var subscriptionTask = billing.GetSubscriptionAsync(cancellationToken);
        var accountTask = billing.GetAccountUsageAsync(cancellationToken);
        await Task.WhenAll(plansTask, providersTask, subscriptionTask, accountTask);
        var (plans, plansError) = PlansOf(await plansTask);
        var providers = ProvidersOf(await providersTask);
        var (subscription, subscriptionError) = SubscriptionOf(await subscriptionTask);
        var (account, accountError) = AccountOf(await accountTask);
        var (project, projectError) = await ProjectOfAsync(billing, scope.ProjectId, account, accountError, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var model = new BillingTabModel(
            scope.ProjectId,
            plans,
            plansError,
            subscription,
            subscriptionError,
            account,
            accountError,
            project,
            projectError,
            options.StripeEnabled || providers.Count > 0,
            scope.User.Info.EmailVerified,
            ConsoleActions.LiveLabel(trigger, now))
        {
            Providers = providers,
            NowUtc = now,
        };
        return await WithProjectPlanAsync(billing, model, cancellationToken);
    }

    private async ValueTask<BillingTabModel> WithProjectPlanAsync(BillingClient billing, BillingTabModel model, CancellationToken cancellationToken)
    {
        if (model.ProjectId is not { Length: > 0 } projectId
            || string.Equals(projectId, options.PlatformProjectId, StringComparison.Ordinal)
            || !model.IsPlatformOwnerAccount)
        {
            return model;
        }

        var choices = ProjectPlanChoices.From(model.Plans);
        return await billing.GetProjectPlanOverrideAsync(projectId, cancellationToken) switch
        {
            ProjectPlanOverrideInfo assigned => model with { CanChangeProjectPlan = true, ProjectPlanOverride = assigned, PlanChoices = choices },
            ApiFailure failure => failure is NotFound ? model with { CanChangeProjectPlan = true, PlanChoices = choices } : model,
        };
    }

    public static async ValueTask<BillingCommandOutcome> ChangeProjectPlanAsync(
        DashboardTabScope scope,
        string platformProjectId,
        string planSlug,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return new BillingValidationFailed("Project required", "Open the Billing page of a project to change its plan.");
        }

        if (string.Equals(projectId, platformProjectId, StringComparison.Ordinal))
        {
            return new BillingValidationFailed("Platform project is unlimited", "The internal terrascale project stays unlimited and cannot be assigned a plan.");
        }

        if (string.Equals(planSlug, ProjectPlanChoices.Inherit, StringComparison.Ordinal))
        {
            return await scope.Client.Billing.ClearProjectPlanOverrideAsync(projectId, cancellationToken) switch
            {
                ProjectPlanCleared => new BillingApplied("Project plan changed", "This project now follows the account plan."),
                ApiFailure failure => ProjectPlanFailure(failure),
            };
        }

        if (!ProjectPlanChoices.IsAssignable(planSlug))
        {
            return new BillingValidationFailed("Choose a valid plan", "Select Same as the account, Free, Hobby, Pro, Enterprise or Platform.");
        }

        return await scope.Client.Billing.SetProjectPlanOverrideAsync(projectId, new SetProjectPlanRequest(planSlug), cancellationToken) switch
        {
            ProjectPlanOverrideInfo saved => new BillingApplied("Project plan changed", $"{saved.ProjectName ?? saved.ProjectId} now uses {saved.PlanName} limits with $0 billed."),
            ApiFailure failure => ProjectPlanFailure(failure),
        };
    }

    private static BillingCommandOutcome ProjectPlanFailure(ApiFailure failure) =>
        failure is Forbidden or Unauthorized
            ? new BillingValidationFailed("Not allowed", "Only the platform owner can change a project's plan.")
            : new BillingApiFailed(DashboardErrorMapper.Map(failure));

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
            BillingRoutes.BillingPageUri(options.PublicUri, input.RequestHost, projectId, BillingRoutes.CheckoutSuccess),
            BillingRoutes.BillingPageUri(options.PublicUri, input.RequestHost, projectId, BillingRoutes.CheckoutCanceled),
            input.Provider,
            cancellationToken);
        return outcome switch
        {
            CheckoutSession session => RedirectOrBlock(session.Url, BillingTabModel.ProviderDisplayName(session.Provider ?? input.Provider)),
            ApiFailure failure => BillingFailures.Checkout(DashboardErrorMapper.Map(failure)),
        };
    }

    public async ValueTask<BillingCommandOutcome> CreatePortalSessionAsync(
        TerraScaleClient sdk,
        string? projectId,
        string? requestHost,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var outcome = await sdk.Billing.CreatePortalSessionAsync(
            BillingRoutes.BillingPageUri(options.PublicUri, requestHost, projectId, null),
            cancellationToken);
        return outcome switch
        {
            BillingPortalSession portal => RedirectOrBlock(portal.Url, "Billing portal"),
            ApiFailure failure => BillingFailures.Portal(DashboardErrorMapper.Map(failure)),
        };
    }

    private static BillingCommandOutcome RedirectOrBlock(string? url, string destination) =>
        url is { Length: > 0 } safeUrl && BillingRoutes.IsSafeRedirect(safeUrl)
            ? new BillingRedirected(safeUrl)
            : new BillingRedirectBlocked(destination);

    private static (IReadOnlyList<BillingPlan> Items, DashboardError? Error) PlansOf(ListBillingPlansOutcome outcome) => outcome switch
    {
        IReadOnlyList<BillingPlan> items => ([.. items.OrderBy(static plan => plan.MonthlyPriceCents)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static IReadOnlyList<PaymentProviderInfo> ProvidersOf(ListPaymentProvidersOutcome outcome) => outcome switch
    {
        IReadOnlyList<PaymentProviderInfo> items => items,
        ApiFailure => [],
    };

    private static (BillingSubscription? Subscription, DashboardError? Error) SubscriptionOf(GetSubscriptionOutcome outcome) => outcome switch
    {
        BillingSubscription subscription => (subscription, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (AccountUsage? Usage, DashboardError? Error) AccountOf(GetAccountUsageOutcome outcome) => outcome switch
    {
        AccountUsage usage => (usage, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static async ValueTask<(BillingProjectUsage? Usage, DashboardError? Error)> ProjectOfAsync(
        BillingClient billing,
        string? projectId,
        AccountUsage? account,
        DashboardError? accountError,
        CancellationToken cancellationToken)
    {
        if (projectId is not { Length: > 0 })
        {
            return (null, null);
        }

        if (account is null)
        {
            return (null, accountError);
        }

        if (account.Items.FirstOrDefault(item => string.Equals(item.ProjectId, projectId, StringComparison.Ordinal)) is { } owned)
        {
            return (new BillingProjectUsage(owned, true), null);
        }

        return await billing.GetProjectUsageAsync(projectId, cancellationToken) switch
        {
            ProjectUsage shared => (new BillingProjectUsage(shared, false), null),
            ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
        };
    }
}
