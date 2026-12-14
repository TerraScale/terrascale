using System.Globalization;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.ViewModels;

public static class LandingPlanText
{
    public static bool IsEnterprise(BillingPlan plan) =>
        string.Equals(plan.Slug, "enterprise", StringComparison.OrdinalIgnoreCase);

    public static bool IsFeatured(BillingPlan plan) =>
        string.Equals(plan.Slug, "pro", StringComparison.OrdinalIgnoreCase);

    public static string Price(BillingPlan plan) =>
        DashboardFormat.MonthlyPrice(plan.MonthlyPriceCents, plan.Currency).Replace("/mo", string.Empty, StringComparison.Ordinal);

    public static string Seats(BillingPlan plan) => plan.Limits switch
    {
        { MaxProjects: <= 1 } => "1 personal project, only you can access it",
        { MaxMembersPerProject: { } seats } => Invariant($"{plan.Limits.MaxProjects - 1} team projects with {seats} seats each"),
        _ => Invariant($"{plan.Limits.MaxProjects - 1} team projects"),
    };

    public static string Resources(BillingPlan plan) =>
        $"{Quantity(plan.Limits.MaxDatabasesPerProject, "database", "databases")} and {Quantity(plan.Limits.MaxBucketsPerProject, "bucket", "buckets")} per project";

    public static string Storage(BillingPlan plan) =>
        plan.Limits.MaxStorageBytes < 0 ? "Unlimited storage" : $"{DashboardFormat.Bytes(plan.Limits.MaxStorageBytes)} storage included";

    public static string Requests(BillingPlan plan) => plan.PerMillionRequestsCents is null
        ? $"{DashboardFormat.Compact(plan.Limits.MaxMonthlyRequests)} origin requests a month, fixed limit"
        : $"{DashboardFormat.Compact(plan.Limits.MaxMonthlyRequests)} origin requests a month";

    public static string? ExtraRequests(BillingPlan plan) => plan.PerMillionRequestsCents is { } rate
        ? $"{Dollars(rate)} per million extra, opt in with a cap"
        : null;

    public static string? MeteredRequests(BillingPlan plan) => plan.PerMillionRequestsCents is { } rate
        ? $"{Dollars(rate)} per million origin requests from the first"
        : null;

    public static string? MeteredStorage(BillingPlan plan) => plan.PerGiBMonthCents is { } rate
        ? $"{Dollars(rate)} per GiB-month, up to {DashboardFormat.Bytes(plan.Limits.MaxStorageBytes)}"
        : null;

    public static string? Rows(BillingPlan plan) => plan.Limits is { IncludedMonthlyRowsRead: { } reads, IncludedMonthlyRowsWritten: { } writes }
        ? $"{DashboardFormat.Compact(reads)} row reads and {DashboardFormat.Compact(writes)} row writes a month"
        : null;

    public static string Regions(BillingPlan plan) =>
        plan.Limits.MaxRegionsPerDatabase == 1 ? "1 region per database" : "Multi-region replication";

    private static string Quantity(int value, string singular, string plural) =>
        value < 0 ? $"unlimited {plural}" : Invariant($"{value} {(value == 1 ? singular : plural)}");

    private static string Dollars(int cents) => Invariant($"${cents / 100m:0.00}");

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
