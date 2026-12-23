namespace TerraScale.Dashboard.Pages.Admin.Models;

public sealed record ProjectPlanChoice(string Slug, string Name, string Limits);

public static class ProjectPlanChoices
{
    public const string Inherit = "inherit";
    public const string InheritName = "Same as the account";
    public const string PlatformSlug = "platform";

    private static readonly (string Slug, string Name)[] Assignable =
    [
        ("free", "Free"),
        ("hobby", "Hobby"),
        ("pro", "Pro"),
        ("enterprise", "Enterprise"),
        (PlatformSlug, "Platform"),
    ];

    public static IReadOnlyList<ProjectPlanChoice> From(IReadOnlyList<BillingPlan> plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        return
        [
            .. Assignable.Select(item =>
                string.Equals(item.Slug, PlatformSlug, StringComparison.Ordinal)
                    ? new ProjectPlanChoice(item.Slug, item.Name, "Unlimited operations, storage, databases and regions")
                    : plans.FirstOrDefault(plan => string.Equals(plan.Slug, item.Slug, StringComparison.Ordinal)) is { } plan
                        ? new ProjectPlanChoice(item.Slug, plan.Name, LimitsSummary(plan.Limits))
                        : new ProjectPlanChoice(item.Slug, item.Name, "Limits unavailable")),
        ];
    }

    public static bool IsAssignable(string slug) =>
        Assignable.Any(item => string.Equals(item.Slug, slug, StringComparison.Ordinal));

    public static string LimitsSummary(PlanLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var ops = limits.MaxMonthlyRequests > 0 ? $"{DashboardFormat.Compact(limits.MaxMonthlyRequests)} ops" : "Unlimited ops";
        var storage = limits.MaxStorageBytes > 0 ? DashboardFormat.Bytes(limits.MaxStorageBytes) : "Unlimited storage";
        var dbs = limits.MaxDatabasesPerProject > 0 ? $"{DashboardFormat.Count(limits.MaxDatabasesPerProject)} DBs" : "Unlimited DBs";
        var regions = limits.MaxRegionsPerDatabase is { } r ? $"{r} {(r == 1 ? "region" : "regions")}" : "All regions";
        return $"{ops} · {storage} · {dbs} · {regions}";
    }
}
