using System.Globalization;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public sealed record BillingCycleProgress(
    int DayElapsed,
    int TotalDays,
    double Ratio,
    string Label,
    string WindowText,
    bool IsPrepaidPass,
    int? DaysRemaining);

public sealed record BillingForecast(
    double DaysElapsed,
    int DaysInMonth,
    long DailyOpsRate,
    long ProjectedMonthEndOps,
    double? ProjectedOpsRatio,
    int? DaysUntilOpsCap,
    double? StorageRatio,
    bool ShouldRecommendUpgrade,
    bool IsUrgent,
    string? RecommendedPlanSlug,
    string Headline,
    string Detail,
    bool RecommendGuardrails = false,
    bool IsEarlyEstimate = false);

public static class BillingForecastCalculator
{
    private const long ProMaxAuthorizedStorageBytes = 500L * 1_073_741_824L;
    private const long ProMaxProjectedOps = 1_400_000_000L;
    private const int ProMaxProjects = 20;

    public static BillingCycleProgress ComputeCycle(BillingTabModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var now = ResolveNowUtc(model);
        if (model.HasLiveSubscription && model.IsPrepaidPass && model.Subscription is { CurrentPeriodEnd: { } end })
        {
            const int totalDays = 30;
            var daysRemaining = Math.Max(0, (int)Math.Ceiling((end - now).TotalDays));
            var dayElapsed = Math.Clamp(totalDays - daysRemaining + 1, 1, totalDays);
            var ratio = Math.Clamp((double)dayElapsed / totalDays, 0d, 1d);
            var label = string.Create(CultureInfo.InvariantCulture, $"Day {dayElapsed} of {totalDays}");
            var windowText = daysRemaining == 0
                ? $"Expires {DashboardFormat.Date(end)} (30-day pass)"
                : string.Create(CultureInfo.InvariantCulture, $"{daysRemaining}d left · expires {DashboardFormat.Date(end)} (30-day pass)");
            return new BillingCycleProgress(dayElapsed, totalDays, ratio, label, windowText, true, daysRemaining);
        }

        if (model.HasLiveSubscription && model.Subscription is { CurrentPeriodEnd: { } renewEnd } subscription)
        {
            var cycleStart = renewEnd.AddMonths(-1);
            var totalDays = Math.Max(1, (int)Math.Round((renewEnd - cycleStart).TotalDays));
            var daysRemaining = Math.Max(0, (int)Math.Ceiling((renewEnd - now).TotalDays));
            var dayElapsed = Math.Clamp(totalDays - daysRemaining + 1, 1, totalDays);
            var ratio = Math.Clamp((double)dayElapsed / totalDays, 0d, 1d);
            var label = string.Create(CultureInfo.InvariantCulture, $"Day {dayElapsed} of {totalDays}");
            var windowText = subscription.CancelAtPeriodEnd
                ? $"Cancels {DashboardFormat.Date(renewEnd)}"
                : $"Renews {DashboardFormat.Date(renewEnd)}";
            return new BillingCycleProgress(dayElapsed, totalDays, ratio, label, windowText, false, daysRemaining);
        }

        return ComputeLimitMonth(model);
    }

    public static BillingCycleProgress ComputeLimitMonth(BillingTabModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var now = ResolveNowUtc(model);
        var periodStart = ResolvePeriodStartUtc(model, now);
        var monthDays = DateTime.DaysInMonth(periodStart.Year, periodStart.Month);
        var monthElapsed = Math.Clamp(now.Day, 1, monthDays);
        var monthRatio = Math.Clamp((double)monthElapsed / monthDays, 0d, 1d);
        var monthLabel = string.Create(CultureInfo.InvariantCulture, $"Day {monthElapsed} of {monthDays}");
        var periodLabel = periodStart.ToString("MMMM yyyy", CultureInfo.InvariantCulture) + " (UTC)";
        var resetDate = periodStart.AddMonths(1).ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        return new BillingCycleProgress(monthElapsed, monthDays, monthRatio, monthLabel, $"{periodLabel} · Resets {resetDate}", false, null);
    }

    public static string LimitPeriodText(BillingTabModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var start = ResolvePeriodStartUtc(model, ResolveNowUtc(model));
        var next = start.AddMonths(1);
        var last = next.AddDays(-1);
        return string.Create(CultureInfo.InvariantCulture, $"Operations count from {start.Day} to {last:d MMMM yyyy} (UTC). The count starts again at zero on {next:d MMMM yyyy}.");
    }

    public static string? PaidPeriodText(BillingTabModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!model.HasLiveSubscription || model.IsPlatformOwnerAccount || model.Subscription is not { CurrentPeriodEnd: { } end } subscription)
        {
            return null;
        }

        var start = model.IsPrepaidPass ? end.AddDays(-30) : end.AddMonths(-1);
        var ending = model.IsPrepaidPass
            ? "It does not renew by itself."
            : subscription.CancelAtPeriodEnd
                ? "It ends on that day."
                : "It renews on that day.";
        return string.Create(CultureInfo.InvariantCulture, $"You have paid for {start:d MMMM yyyy} to {end:d MMMM yyyy}. {ending} This does not change when the operations count starts again.");
    }

    public static BillingForecast ComputeForecast(BillingTabModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var now = ResolveNowUtc(model);
        var periodStart = ResolvePeriodStartUtc(model, now);
        var daysInMonth = DateTime.DaysInMonth(periodStart.Year, periodStart.Month);
        var daysElapsed = Math.Clamp((now - periodStart).TotalDays, 1.0, daysInMonth);
        if (model.Account is not { } account)
        {
            return new BillingForecast(
                daysElapsed,
                daysInMonth,
                0,
                0,
                null,
                null,
                null,
                false,
                false,
                null,
                "Usage telemetry loading",
                "Run-rate projection appears once monthly usage loads.");
        }

        var dailyOpsRate = (long)Math.Round(account.MonthlyRequests / daysElapsed);
        var projectedOps = Math.Max(account.MonthlyRequests, dailyOpsRate * daysInMonth);
        if (model.IsPlatformOwnerAccount)
        {
            return new BillingForecast(
                daysElapsed,
                daysInMonth,
                dailyOpsRate,
                projectedOps,
                null,
                null,
                null,
                false,
                false,
                null,
                "Unlimited platform access",
                "Your platform owner account has unrestricted access without billing. Assign plan overrides to individual projects in Admin.");
        }

        var opsLimit = BillingUsage.OperationLimit(account);
        var storageLimit = BillingUsage.StorageLimit(account);
        var opsMetered = BillingUsage.OperationsMetered(account);
        double? projectedOpsRatio = opsLimit > 0 && opsMetered ? (double)projectedOps / opsLimit : null;
        double? storageRatio = BillingUsage.Ratio(account.StorageBytes, storageLimit);
        int? daysUntilCap = opsLimit > 0
            && opsMetered
            && dailyOpsRate > 0
            && account.MonthlyRequests < opsLimit
            && projectedOps >= opsLimit
                ? Math.Max(1, (int)Math.Ceiling((opsLimit - account.MonthlyRequests) / (double)dailyOpsRate))
                : null;
        var bestFitSlug = BestFitPlanSlug(model.Plans, account, projectedOps);
        var isEarly = daysElapsed < 3.0;
        var isOver = BillingUsage.IsOver(account);
        var shouldRecommend = !string.Equals(account.EffectivePlanSlug, "enterprise", StringComparison.Ordinal)
            && (isOver
                || projectedOpsRatio >= 0.80
                || storageRatio >= 0.80);
        var proMaxStorageBytes = model.PlanOf("pro")?.MaxAuthorizedStorageBytes ?? ProMaxAuthorizedStorageBytes;
        var recommendGuardrails = shouldRecommend
            && string.Equals(account.EffectivePlanSlug, "pro", StringComparison.Ordinal)
            && model.SupportsGuardrails
            && account.ProjectsCount <= ProMaxProjects
            && account.StorageBytes <= proMaxStorageBytes
            && projectedOps <= ProMaxProjectedOps;
        string? recommendedSlug = null;
        if (shouldRecommend && !recommendGuardrails)
        {
            var currentRank = PlanRank(account.EffectivePlanSlug);
            recommendedSlug = bestFitSlug is not null && PlanRank(bestFitSlug) > currentRank
                ? bestFitSlug
                : model.RecommendedSlug is { } fallback && PlanRank(fallback) > currentRank
                    ? fallback
                    : account.EffectivePlanSlug is "free" or "hobby"
                        ? "pro"
                        : "enterprise";
        }

        var isUrgent = isOver
            || (!isEarly && projectedOpsRatio >= 1.0)
            || storageRatio >= 0.95;
        var nextName = recommendedSlug is { } slug ? model.NameOf(slug) : null;
        var (headline, detail) = recommendGuardrails
            ? BuildGuardrailsSummary(account, dailyOpsRate, projectedOps, opsLimit, storageLimit, projectedOpsRatio, isOver)
            : BuildSummary(
                model,
                account,
                dailyOpsRate,
                projectedOps,
                opsLimit,
                storageLimit,
                opsMetered,
                projectedOpsRatio,
                daysUntilCap,
                storageRatio,
                isOver,
                recommendedSlug,
                nextName);
        if (isEarly && shouldRecommend && !isOver)
        {
            detail = $"Early-month estimate · {detail}";
        }

        return new BillingForecast(
            daysElapsed,
            daysInMonth,
            dailyOpsRate,
            projectedOps,
            projectedOpsRatio,
            daysUntilCap,
            storageRatio,
            shouldRecommend,
            isUrgent,
            recommendedSlug,
            headline,
            detail,
            recommendGuardrails,
            isEarly);
    }

    private static DateTimeOffset ResolveNowUtc(BillingTabModel model) =>
        (model.NowUtc == default ? TimeProvider.System.GetUtcNow() : model.NowUtc).ToUniversalTime();

    private static DateTimeOffset ResolvePeriodStartUtc(BillingTabModel model, DateTimeOffset nowUtc) =>
        BillingUsage.PeriodStartUtc(model.Account?.Period)
            ?? BillingUsage.PeriodStartUtc(model.Project?.Usage.Period)
            ?? new DateTimeOffset(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, TimeSpan.Zero);

    private static string? BestFitPlanSlug(IReadOnlyList<BillingPlan> plans, AccountUsage account, long projectedOps)
    {
        var requiredOps = Math.Max(account.MonthlyRequests, projectedOps);
        foreach (var plan in plans
            .Where(static plan => !string.Equals(plan.Slug, "scale", StringComparison.Ordinal))
            .OrderBy(static plan => plan.MonthlyPriceCents))
        {
            var isEnterprise = string.Equals(plan.Slug, "enterprise", StringComparison.Ordinal);
            var opsFits = isEnterprise
                || plan.Limits.MaxMonthlyRequests <= 0
                || requiredOps < plan.Limits.MaxMonthlyRequests * 0.80;
            var storageFits = isEnterprise
                || plan.Limits.MaxStorageBytes <= 0
                || account.StorageBytes < plan.Limits.MaxStorageBytes * 0.80;
            var projectsFit = plan.Limits.MaxProjects <= 0
                || account.ProjectsCount <= plan.Limits.MaxProjects;
            if (opsFits && storageFits && projectsFit)
            {
                return plan.Slug;
            }
        }

        return plans.Any(static plan => string.Equals(plan.Slug, "enterprise", StringComparison.Ordinal))
            ? "enterprise"
            : null;
    }

    private static int PlanRank(string? slug) => slug switch
    {
        "free" => 0,
        "hobby" => 1,
        "pro" => 2,
        "scale" => 2,
        "enterprise" => 3,
        "platform" => 4,
        _ => 0,
    };

    private static (string Headline, string Detail) BuildGuardrailsSummary(
        AccountUsage account,
        long dailyOpsRate,
        long projectedOps,
        long opsLimit,
        long storageLimit,
        double? projectedOpsRatio,
        bool isOver)
    {
        var headline = isOver
            ? "Pro included limit reached"
            : "Projected to exceed included Pro allowance";
        if (isOver)
        {
            return (
                headline,
                "Enable or raise Spending Guardrails ($0.75/1M ops, $1.00/GiB) to continue without upgrading to $999 Enterprise.");
        }

        if (projectedOpsRatio >= 0.80 && opsLimit > 0)
        {
            return (
                headline,
                $"At {DashboardFormat.Compact(dailyOpsRate)} ops/day, projected pace is {DashboardFormat.Compact(projectedOps)} vs {DashboardFormat.Compact(opsLimit)} included. Enable or raise Spending Guardrails ($0.75/1M ops, $1.00/GiB) instead of upgrading to $999 Enterprise.");
        }

        return (
            headline,
            $"{DashboardFormat.Bytes(account.StorageBytes)} of {DashboardFormat.Bytes(storageLimit)} used. Enable or raise Spending Guardrails ($0.75/1M ops, $1.00/GiB) instead of upgrading to $999 Enterprise.");
    }

    private static (string Headline, string Detail) BuildSummary(
        BillingTabModel model,
        AccountUsage account,
        long dailyOpsRate,
        long projectedOps,
        long opsLimit,
        long storageLimit,
        bool opsMetered,
        double? projectedOpsRatio,
        int? daysUntilCap,
        double? storageRatio,
        bool isOver,
        string? recommendedSlug,
        string? nextName)
    {
        if (isOver)
        {
            if (model.IsPrepaidPass && !string.Equals(recommendedSlug, "enterprise", StringComparison.Ordinal))
            {
                var expiryText = model.Subscription?.CurrentPeriodEnd is { } end
                    ? $"when your 30-day {model.ProviderName} pass expires on {DashboardFormat.Date(end)}"
                    : $"when your 30-day {model.ProviderName} pass expires";
                var passDetail = nextName is not null
                    ? $"Current usage exceeds {model.EffectiveName} limits. Prepaid passes cannot switch tiers mid-cycle — switch to {nextName} {expiryText}, or free up space before the next reset."
                    : $"Current usage exceeds {model.EffectiveName} limits. Prepaid passes cannot switch tiers mid-cycle — change plans {expiryText}, or free up space before the next reset.";
                return ("Plan limit reached", passDetail);
            }

            var detail = nextName is not null
                ? $"Current usage exceeds {model.EffectiveName} limits. Upgrade to {nextName} to resume full throughput."
                : $"Current usage exceeds {model.EffectiveName} limits. Contact support or free up space to resume full throughput.";
            return ("Plan limit reached", detail);
        }

        if (projectedOpsRatio >= 1.0 && daysUntilCap is { } days)
        {
            var headline = string.Create(CultureInfo.InvariantCulture, $"Projected to hit {model.EffectiveName} ops limit in ~{days}d");
            string paceSuffix;
            if (model.IsPrepaidPass && nextName is not null && !string.Equals(recommendedSlug, "enterprise", StringComparison.Ordinal))
            {
                var endNote = model.Subscription?.CurrentPeriodEnd is { } end
                    ? $" after your pass expires on {DashboardFormat.Date(end)}"
                    : " after your 30-day pass expires";
                paceSuffix = $"You can switch to {nextName}{endNote}.";
            }
            else
            {
                paceSuffix = nextName is not null ? $"{nextName} covers this pace." : "Consider raising your operations limit.";
            }

            var detail = $"At {DashboardFormat.Compact(dailyOpsRate)} ops/day, month-end pace is {DashboardFormat.Compact(projectedOps)} vs {DashboardFormat.Compact(opsLimit)} included. {paceSuffix}";
            return (headline, detail);
        }

        if (storageRatio is { } urgentStorage && urgentStorage >= 0.95)
        {
            return (
                $"Storage at {DashboardFormat.Percent(urgentStorage)} of {model.EffectiveName} limit",
                $"{DashboardFormat.Bytes(account.StorageBytes)} of {DashboardFormat.Bytes(storageLimit)} used. Plan ahead before writes pause at 100%.");
        }

        if (projectedOpsRatio is { } opsRatio && opsRatio >= 0.80)
        {
            return (
                $"Approaching {model.EffectiveName} monthly ops pace",
                $"Projected {DashboardFormat.Compact(projectedOps)} of {DashboardFormat.Compact(opsLimit)} ops ({DashboardFormat.Percent(opsRatio)}) by month end. Next month may reach your limit.");
        }

        if (storageRatio is { } nearStorage && nearStorage >= 0.80)
        {
            return (
                $"Storage at {DashboardFormat.Percent(nearStorage)} of {model.EffectiveName} limit",
                $"{DashboardFormat.Bytes(account.StorageBytes)} of {DashboardFormat.Bytes(storageLimit)} used. Plan ahead before writes pause at 100%.");
        }

        var calmDetail = opsLimit > 0 && opsMetered
            ? $"Projected {DashboardFormat.Compact(projectedOps)} of {DashboardFormat.Compact(opsLimit)} ops · {DashboardFormat.Bytes(account.StorageBytes)} of {(storageLimit > 0 ? DashboardFormat.Bytes(storageLimit) : "Unlimited")} storage."
            : $"{DashboardFormat.Compact(account.MonthlyRequests)} ops · {DashboardFormat.Bytes(account.StorageBytes)} storage this month.";
        return ("On track for this month", calmDetail);
    }
}
