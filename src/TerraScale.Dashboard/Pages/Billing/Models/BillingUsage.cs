using System.Globalization;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public static class BillingUsage
{
    public static long StorageLimit(AccountUsage account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.StorageBudget?.StorageLimitBytes ?? account.Limits.MaxStorageBytes;
    }

    public static long OperationLimit(AccountUsage account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.RequestBudget is { CapCents: > 0, Stopped: false } budget ? budget.RequestLimit : account.Limits.MaxMonthlyRequests;
    }

    public static bool OperationsMetered(AccountUsage account) =>
        account is { EffectivePlanSlug: "free" or "hobby" or "pro" } && OperationLimit(account) > 0;

    public static bool OperationsBlocked(AccountUsage account) =>
        OperationsMetered(account) && account.MonthlyRequests >= OperationLimit(account);

    public static bool IsOver(AccountUsage account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return AtOrOver(account.StorageBytes, StorageLimit(account))
            || (account.Limits.MaxProjects > 0 && account.ProjectsCount > account.Limits.MaxProjects)
            || OperationsBlocked(account);
    }

    public static bool HasNearLimit(AccountUsage account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return Near(account.StorageBytes, StorageLimit(account))
            || (OperationsMetered(account) && Near(account.MonthlyRequests, OperationLimit(account)));
    }

    public static bool CanExtendOperations(AccountUsage account) =>
        account is { EffectivePlanSlug: "pro", RequestBudget: { CapCents: 0, Stopped: false } } && OperationsBlocked(account);

    public static bool CanExtendStorage(AccountUsage account) =>
        account is { EffectivePlanSlug: "pro", StorageBudget: { } storage } && storage.ExtraGiB < storage.MaxExtraGiB
        && AtOrOver(account.StorageBytes, StorageLimit(account));

    public static bool AtOrOver(long used, long limit) => limit > 0 && used >= limit;

    public static bool Near(long used, long limit) => limit > 0 && (double)used / limit >= 0.8d;

    public static double? Ratio(long used, long? limit) => limit is > 0 ? (double)used / limit.Value : null;

    public static string PercentText(long used, long total) =>
        total > 0 ? DashboardFormat.Percent((double)used / total) : "0%";

    public static string? OperationLimitText(AccountUsage account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.EffectivePlanSlug == "scale" || OperationLimit(account) <= 0 ? null : DashboardFormat.Compact(OperationLimit(account));
    }

    public static double? OperationRatio(AccountUsage account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.EffectivePlanSlug == "scale" ? null : Ratio(account.MonthlyRequests, OperationLimit(account));
    }

    public static string? PeriodLabel(string? period) =>
        PeriodStart(period) is { } start ? start.ToString("MMMM yyyy", CultureInfo.InvariantCulture) + " (UTC)" : period;

    public static string? ResetLabel(string? period) =>
        PeriodStart(period) is { } start
            ? start.AddMonths(1).ToString("d MMMM yyyy", CultureInfo.InvariantCulture) + " at 00:00 UTC"
            : null;

    public static DateTimeOffset? PeriodStartUtc(string? period) =>
        PeriodStart(period) is { } start ? new DateTimeOffset(start, TimeSpan.Zero) : null;

    private static DateTime? PeriodStart(string? period) =>
        DateTime.TryParseExact(period, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start)
            ? start
            : null;
}
