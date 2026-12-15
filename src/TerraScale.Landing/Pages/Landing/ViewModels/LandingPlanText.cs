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

    public static string? TeamProjects(BillingPlan plan) => plan.Limits.MaxProjects > 1
        ? $"{Quantity(plan.Limits.MaxProjects - 1, "team project", "team projects")} with unlimited collaborators"
        : null;

    public static string Resources(BillingPlan plan) =>
        $"{Quantity(plan.Limits.MaxDatabasesPerProject, "database", "databases")} and {Quantity(plan.Limits.MaxBucketsPerProject, "bucket", "buckets")} per project";

    public static string Storage(BillingPlan plan) =>
        plan.Limits.MaxStorageBytes < 0 ? "Unlimited storage" : $"{DashboardFormat.Bytes(plan.Limits.MaxStorageBytes)} storage included";

    public static string Requests(BillingPlan plan) => plan.PerMillionRequestsCents is null
        ? $"{DashboardFormat.Compact(plan.Limits.MaxMonthlyRequests)} database operations a month, fixed limit"
        : $"{DashboardFormat.Compact(plan.Limits.MaxMonthlyRequests)} database operations a month";

    public static string? ExtraRequests(BillingPlan plan) => plan.PerMillionRequestsCents is { } rate
        ? $"{Dollars(rate)} per million extra operations · opt in with a cap"
        : null;

    public static string? ExtraStorage(BillingPlan plan) => plan is { PerExtraGiBMonthCents: { } rate, MaxAuthorizedStorageBytes: { } total }
        ? $"{Dollars(rate)} per extra GiB-month · opt in up to {DashboardFormat.Bytes(total)}"
        : null;

    public static string? MeteredRequests(BillingPlan plan) => plan.PerMillionRequestsCents is { } rate
        ? $"{Dollars(rate)} per million database operations, metered from the first operation"
        : null;

    public static string? MeteredStorage(BillingPlan plan) => plan.PerGiBMonthCents is { } rate
        ? $"{Dollars(rate)} per GiB-month, up to {DashboardFormat.Bytes(plan.Limits.MaxStorageBytes)}"
        : null;

    public static string Regions(BillingPlan plan) => plan.Limits.MaxRegionsPerDatabase switch
    {
        1 => "1 region per database",
        int regions and > 1 => Invariant($"Up to {regions} regions per database"),
        _ => "Multi-region replication",
    };

    private static string Quantity(int value, string singular, string plural) =>
        value < 0 ? $"Unlimited {plural}" : Invariant($"{value} {(value == 1 ? singular : plural)}");

    private static string Dollars(int cents) => Invariant($"${cents / 100m:0.00}");

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
