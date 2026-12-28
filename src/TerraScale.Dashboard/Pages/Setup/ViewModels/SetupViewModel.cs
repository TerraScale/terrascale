using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Setup.Models;
using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Setup.ViewModels;

public sealed partial class SetupViewModel(DashboardOptions options)
{
    public async ValueTask<SetupModel> LoadAsync(DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(view);
        var client = scope.Client;
        var plansTask = client.Billing.ListPlansAsync(cancellationToken);
        var providersTask = client.Billing.ListProvidersAsync(cancellationToken);
        var subscriptionTask = client.Billing.GetSubscriptionAsync(cancellationToken);
        var usageTask = client.Billing.GetAccountUsageAsync(cancellationToken);
        var discoveryTask = client.Discovery.GetDiscoveryAsync(cancellationToken);
        var projectsTask = scope.InitialShell is null ? PagedListing.ProjectsAsync(client, cancellationToken) : null;
        await Task.WhenAll(new Task?[] { plansTask, providersTask, subscriptionTask, usageTask, discoveryTask, projectsTask }.OfType<Task>());

        var (plans, plansError) = PlansOf(await plansTask);
        var (providers, providersError) = ProvidersOf(await providersTask);
        var (subscription, subscriptionError) = SubscriptionOf(await subscriptionTask);
        var (usage, usageError) = UsageOf(await usageTask);
        var (projects, projectsError, platformOwner) = projectsTask is null
            ? (scope.InitialShell!.Projects, scope.InitialShell.ProjectsError, scope.InitialShell.PlatformOwner)
            : ProjectsOf(await projectsTask);
        var project = projectsError is null ? OwnedProject(projects, scope.User.Id, scope.ProjectId) : null;
        var (database, databaseError) = project is null
            ? ((DatabaseInfo?)null, (DashboardError?)null)
            : await DatabaseOfAsync(client, project.Id, view[SetupRoutes.DatabaseQuery], cancellationToken);

        var chosen = view[SetupRoutes.PlanQuery] is { Length: > 0 } requested
            && SetupRoutes.IsPlanSlug(requested)
            && requested != SetupRoutes.EnterpriseSlug
            && (requested == SetupRoutes.FreeSlug || plansError is not null || plans.Any(plan => string.Equals(plan.Slug, requested, StringComparison.Ordinal)))
            ? requested
            : null;
        var model = new SetupModel(
            SetupStep.Plan,
            plans,
            plansError,
            subscription,
            subscriptionError,
            usage,
            usageError,
            chosen,
            SetupRoutes.CheckoutOf(view[SetupRoutes.CheckoutQuery]),
            project,
            projectsError,
            projects.Count(project => !string.Equals(project.OwnerId, scope.User.Id, StringComparison.Ordinal)),
            database,
            databaseError,
            [],
            null,
            options.StripeEnabled || providers.Count > 0,
            scope.User.Info.EmailVerified,
            platformOwner)
        {
            Providers = providers,
            ProvidersError = providersError,
        };
        var (regions, regionsError) = RegionsOf(await discoveryTask, database, model.MaxRegions);
        model = model with { Regions = regions, RegionsError = regionsError };
        return model with { Step = StepFor(model, SetupRoutes.StepOf(view[SetupRoutes.StepQuery])) };
    }

    public static SetupStep StepFor(SetupModel model, SetupStep? requested)
    {
        ArgumentNullException.ThrowIfNull(model);
        var furthest = !model.PlanDone ? SetupStep.Plan
            : !model.ProjectDone ? SetupStep.Project
            : !model.DatabaseDone ? SetupStep.Database
            : SetupStep.Review;
        return requested is { } step && step <= furthest ? step : furthest;
    }

    public static ProjectInfo? OwnedProject(IReadOnlyList<ProjectInfo> projects, string userId, string? preferredId)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var owned = projects
            .Where(project => !project.IsPlatform && string.Equals(project.OwnerId, userId, StringComparison.Ordinal))
            .ToArray();
        return owned.FirstOrDefault(project => string.Equals(project.Id, preferredId, StringComparison.Ordinal))
            ?? owned.FirstOrDefault(static project => project.IsPersonal);
    }

    private static async ValueTask<(DatabaseInfo? Database, DashboardError? Error)> DatabaseOfAsync(
        TerraScaleClient client,
        string projectId,
        string requested,
        CancellationToken cancellationToken) =>
        await client.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<DatabaseInfo> items => (PickDatabase(items, requested), null),
            ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Databases unavailable" }),
        };

    public static DatabaseInfo? PickDatabase(IReadOnlyList<DatabaseInfo> items, string? requested)
    {
        ArgumentNullException.ThrowIfNull(items);
        var standard = items.Where(static database => database.Tenant is null && !database.IsPlatform).OrderBy(static database => database.CreatedAt).ToArray();
        return standard.FirstOrDefault(database => string.Equals(database.Name, requested, StringComparison.Ordinal))
            ?? standard.FirstOrDefault();
    }

    private static (IReadOnlyList<SetupRegionOption> Regions, DashboardError? Error) RegionsOf(
        GetDiscoveryOutcome outcome,
        DatabaseInfo? database,
        int? maxRegions) => outcome switch
        {
            DiscoveryResponse discovery => (RegionOptions(discovery, database, maxRegions), null),
            ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with { Title = "Regions unavailable" }),
        };

    public static IReadOnlyList<SetupRegionOption> RegionOptions(DiscoveryResponse discovery, DatabaseInfo? database, int? maxRegions)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        var local = discovery.Region.Trim().ToLowerInvariant();
        var peers = discovery.Regions
            .GroupBy(static peer => peer.Region.Trim().ToLowerInvariant(), StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Any(static peer => peer.IsHealthy), StringComparer.Ordinal);
        if (local.Length > 0)
        {
            peers[local] = true;
        }

        var ordered = peers.Keys
            .OrderByDescending(code => string.Equals(code, local, StringComparison.Ordinal))
            .ThenBy(static code => RegionCatalog.Resolve(code).Name, StringComparer.Ordinal)
            .ToArray();
        var created = database?.Regions.Select(static region => region.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var defaults = ordered.Where(code => peers[code]).Take(maxRegions is { } max and > 0 ? max : 1).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. ordered.Select(code =>
            {
                var meta = RegionCatalog.Resolve(code);
                var selected = created is not null ? created.Contains(code) : defaults.Contains(code);
                return new SetupRegionOption(code, meta.Name, meta.Country, peers[code], string.Equals(code, local, StringComparison.Ordinal), selected);
            }),
        ];
    }

    private static (IReadOnlyList<BillingPlan> Plans, DashboardError? Error) PlansOf(ListBillingPlansOutcome outcome) => outcome switch
    {
        IReadOnlyList<BillingPlan> items => ([.. items.OrderBy(static plan => plan.Slug == SetupRoutes.EnterpriseSlug).ThenBy(static plan => plan.MonthlyPriceCents)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with { Title = "Plans unavailable" }),
    };

    private static (IReadOnlyList<PaymentProviderInfo> Providers, DashboardError? Error) ProvidersOf(ListPaymentProvidersOutcome outcome) => outcome switch
    {
        IReadOnlyList<PaymentProviderInfo> items => (items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with { Title = "Payment methods unavailable" }),
    };

    private static (BillingSubscription? Subscription, DashboardError? Error) SubscriptionOf(GetSubscriptionOutcome outcome) => outcome switch
    {
        BillingSubscription subscription => (subscription, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Subscription unavailable" }),
    };

    private static (AccountUsage? Usage, DashboardError? Error) UsageOf(GetAccountUsageOutcome outcome) => outcome switch
    {
        AccountUsage usage => (usage, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Plan limits unavailable" }),
    };

    private static (IReadOnlyList<ProjectInfo> Projects, DashboardError? Error, bool PlatformOwner) ProjectsOf(PagedListingOutcome<ProjectInfo> outcome)
    {
        var (projects, error) = ShellViewModel.ProjectsOf(outcome);
        return (projects, error, ShellViewModel.OwnsPlatform(outcome));
    }

    internal static bool IsDuplicate(ApiFailure failure) =>
        failure is Conflict { Code: ApiErrorCodes.Conflict or ApiErrorCodes.UniqueViolation or FirstRunContract.ProjectExistsCode or FirstRunContract.DatabaseExistsCode };

    internal static SetupCommandOutcome CheckoutFailure(ApiFailure failure) =>
        BillingFailures.Checkout(DashboardErrorMapper.Map(failure)) switch
        {
            BillingUnavailable unavailable => new SetupUnavailable(unavailable.Title, unavailable.Message),
            BillingValidationFailed invalid => new SetupInvalid(invalid.Title, invalid.Message),
            BillingApiFailed failed => new SetupFailed(failed.Error),
            BillingRedirected redirected => new SetupRedirected(redirected.Url),
            BillingApplied applied => new SetupInvalid(applied.Title, applied.Message),
            BillingRedirectBlocked => new SetupInvalid("Redirect blocked", "Checkout returned an unsafe redirect URL."),
        };
}
