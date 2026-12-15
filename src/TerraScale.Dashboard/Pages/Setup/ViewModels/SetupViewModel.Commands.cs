using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Setup.Models;
using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Setup.ViewModels;

public sealed partial class SetupViewModel
{
    public async ValueTask<SetupCommandOutcome> StartCheckoutAsync(TerraScaleClient client, SetupCheckoutInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(input);
        if (!SetupRoutes.IsPlanSlug(input.PlanSlug) || input.PlanSlug is SetupRoutes.FreeSlug or SetupRoutes.EnterpriseSlug)
        {
            return new SetupInvalid("Choose a plan", "Choose Hobby or Pro to continue to checkout.");
        }

        SetupCommandOutcome? blocked = await client.Billing.GetSubscriptionAsync(cancellationToken) switch
        {
            BillingSubscription { StripeSubscriptionId.Length: > 0 } existing when BillingRoutes.GrantsPlan(existing.Status) && string.Equals(existing.PlanSlug, input.PlanSlug, StringComparison.Ordinal) =>
                new SetupRedirected(SetupRoutes.PageUrl(SetupStep.Plan, plan: input.PlanSlug, checkout: SetupRoutes.CheckoutSuccess)),
            BillingSubscription { StripeSubscriptionId.Length: > 0 } existing when BillingRoutes.GrantsPlan(existing.Status) =>
                new SetupInvalid("You already have a subscription", "Change plans for an existing subscription in Billing, then continue setup."),
            BillingSubscription { StripeSubscriptionId.Length: > 0, Status: "incomplete" or "unpaid" or "paused" } =>
                new SetupInvalid("Finish your subscription in Billing", "Your existing subscription is waiting on payment. Finish or cancel it in Billing before starting a new checkout."),
            BillingSubscription => null,
            ApiFailure failure => new SetupFailed(DashboardErrorMapper.Map(failure) with { Title = "Subscription unavailable" }),
        };
        if (blocked is { } outcome)
        {
            return outcome;
        }

        var returnBase = BillingRoutes.ReturnBase(options.PublicUri, input.RequestHost);
        var success = new Uri(returnBase, SetupRoutes.PageUrl(SetupStep.Plan, plan: input.PlanSlug, checkout: SetupRoutes.CheckoutSuccess));
        var cancel = new Uri(returnBase, SetupRoutes.PageUrl(SetupStep.Plan, plan: input.PlanSlug, checkout: SetupRoutes.CheckoutCanceled));
        return await client.Billing.CreateCheckoutAsync(input.PlanSlug, success, cancel, cancellationToken) switch
        {
            CheckoutSession { Url: { Length: > 0 } url } when BillingRoutes.IsSafeRedirect(url) => new SetupRedirected(url),
            CheckoutSession => new SetupInvalid("Redirect blocked", "Stripe checkout returned an unsafe redirect URL."),
            ApiFailure failure when failure is Conflict { Code: ApiErrorCodes.SubscriptionExists } =>
                new SetupInvalid("You already have a subscription", "Stripe already has a subscription for your account. If you just paid, this page updates once Stripe confirms it. Otherwise manage it in Billing."),
            ApiFailure failure => CheckoutFailure(failure),
        };
    }

    public static async ValueTask<SetupCommandOutcome> CreateProjectAsync(
        TerraScaleClient client,
        string userId,
        SetupProjectInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name.Trim();
        if (!SchemaForms.IsName(name))
        {
            return new SetupInvalid("Check the project name", "Project names start with a lowercase letter and use a-z, 0-9 or _ (up to 63 characters).");
        }

        using var lease = await SetupGate.EnterAsync(userId, cancellationToken);
        var (projects, error) = ShellViewModel.ProjectsOf(await PagedListing.ProjectsAsync(client, cancellationToken));
        if (error is not null)
        {
            return new SetupFailed(error with { Title = "Projects unavailable" });
        }

        if (OwnedProject(projects, userId, null) is { } personal)
        {
            return Continue(personal, input.Plan);
        }

        return await client.Projects.CreateAsync(name, cancellationToken) switch
        {
            ProjectInfo project => Continue(project, input.Plan),
            ApiFailure failure when IsDuplicate(failure) => await ExistingProjectAsync(client, userId, name, input.Plan, failure, cancellationToken),
            ApiFailure failure => new SetupFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<SetupCommandOutcome> ExistingProjectAsync(
        TerraScaleClient client,
        string userId,
        string name,
        string? plan,
        ApiFailure original,
        CancellationToken cancellationToken)
    {
        var (projects, _) = ShellViewModel.ProjectsOf(await PagedListing.ProjectsAsync(client, cancellationToken));
        var existing = projects.FirstOrDefault(project =>
            !project.IsPlatform
            && string.Equals(project.OwnerId, userId, StringComparison.Ordinal)
            && string.Equals(project.Name, name, StringComparison.Ordinal));
        return existing is not null ? Continue(existing, plan) : new SetupFailed(DashboardErrorMapper.Map(original));
    }

    private static SetupRedirected Continue(ProjectInfo project, string? plan) =>
        new(SetupRoutes.PageUrl(SetupStep.Database, project.Id, plan), project.Id);

    public static async ValueTask<SetupCommandOutcome> CreateDatabaseAsync(
        TerraScaleClient client,
        string userId,
        string? projectId,
        SetupDatabaseInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(input);
        if (projectId is not { Length: > 0 })
        {
            return new SetupInvalid("Create your project first", "Go back one step and create your project before adding a database.");
        }

        var name = input.Name.Trim();
        if (!SchemaForms.IsName(name))
        {
            return new SetupInvalid("Check the database name", "Database names start with a lowercase letter and use a-z, 0-9 or _ (up to 63 characters).");
        }

        using var lease = await SetupGate.EnterAsync(userId, cancellationToken);
        var projectTask = client.Projects.GetProjectAsync(projectId, cancellationToken);
        var databasesTask = client.Projects.ListDatabasesAsync(projectId, cancellationToken);
        var discoveryTask = client.Discovery.GetDiscoveryAsync(cancellationToken);
        var usageTask = client.Billing.GetAccountUsageAsync(cancellationToken);
        await Task.WhenAll(projectTask, databasesTask, discoveryTask, usageTask);
        SetupCommandOutcome? refused = await projectTask switch
        {
            ProjectInfo { IsPlatform: false } owned when string.Equals(owned.OwnerId, userId, StringComparison.Ordinal) => null,
            ProjectInfo => new SetupInvalid("Project not available for setup", "Setup creates databases only in a project you own. Open Databases to work in a shared project."),
            ApiFailure failure => new SetupFailed(DashboardErrorMapper.Map(failure)),
        };
        refused ??= await databasesTask switch
        {
            IReadOnlyList<DatabaseInfo> items when PickDatabase(items, name) is { } existing => Review(projectId, existing.Name, input.Plan),
            IReadOnlyList<DatabaseInfo> => null,
            ApiFailure failure => new SetupFailed(DashboardErrorMapper.Map(failure) with { Title = "Databases unavailable" }),
        };
        if (refused is { } stop)
        {
            return stop;
        }

        var regions = input.Regions.Select(static region => region.Trim().ToLowerInvariant()).Where(static region => region.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        int? maxRegions = await usageTask switch
        {
            AccountUsage usage => usage.Limits.MaxRegionsPerDatabase,
            ApiFailure => null,
        };
        HashSet<string>? eligible = await discoveryTask switch
        {
            DiscoveryResponse discovery => RegionOptions(discovery, null, maxRegions).Where(static region => region.Available).Select(static region => region.Code).ToHashSet(StringComparer.Ordinal),
            ApiFailure => null,
        };
        if (eligible is null)
        {
            return new SetupUnavailable("Regions unavailable", "We couldn't load the available regions, so nothing was created. Try again in a moment.");
        }

        if (regions.Length == 0 && eligible.Count > 0)
        {
            return new SetupInvalid("Choose a region", "Select at least one region for your database.");
        }

        if (regions.FirstOrDefault(region => !eligible.Contains(region)) is { } unknown)
        {
            return new SetupInvalid("Region unavailable", $"{unknown.ToUpperInvariant()} is not available for new databases right now. Choose another region.");
        }

        if (maxRegions is { } max and > 0 && regions.Length > max)
        {
            return new SetupInvalid("Too many regions", max == 1
                ? "Your current plan places each database in one region. Choose one region, or upgrade to Pro for up to three."
                : $"Your current plan allows up to {max} regions per database.");
        }

        return await client.Projects.CreateDatabaseAsync(projectId, name, regions.Length > 0 ? regions : null, cancellationToken) switch
        {
            DatabaseInfo database => Review(projectId, database.Name, input.Plan),
            ApiFailure failure when IsDuplicate(failure) => await client.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
            {
                IReadOnlyList<DatabaseInfo> items when items.Any(item => string.Equals(item.Name, name, StringComparison.Ordinal)) => Review(projectId, name, input.Plan),
                IReadOnlyList<DatabaseInfo> or ApiFailure => new SetupFailed(DashboardErrorMapper.Map(failure)),
            },
            ApiFailure failure => new SetupFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    private static SetupRedirected Review(string projectId, string database, string? plan) =>
        new(SetupRoutes.PageUrl(SetupStep.Review, projectId, plan, database), projectId);
}
