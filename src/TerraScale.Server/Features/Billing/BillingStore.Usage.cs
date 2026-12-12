using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public readonly union AccountUsageOutcome(AccountUsageResponse, BillingStorageError);

public sealed partial class BillingStore
{
    private readonly record struct AccountPlan(SubscriptionInfo Subscription, PlanInfo Effective);

    private readonly union AccountPlanOutcome(AccountPlan, BillingStorageError);

    public async ValueTask<ProjectUsageOutcome> GetProjectUsageAsync(
        string projectId,
        string ownerId,
        CancellationToken cancellationToken)
    {
        var plan = await ReadAccountPlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            AccountPlan account => await BuildProjectUsagesAsync([projectId], account, CurrentPeriod(), cancellationToken) switch
            {
                List<ProjectUsageResponse> { Count: 1 } usages => usages[0],
                List<ProjectUsageResponse> => new BillingStorageError($"Usage for project '{projectId}' was not measured."),
                BillingStorageError s => s,
            },
            BillingStorageError s => s,
        };
    }

    public async ValueTask<AccountUsageOutcome> GetAccountUsageAsync(string userId, CancellationToken cancellationToken)
    {
        var plan = await ReadAccountPlanAsync(userId, cancellationToken);
        return plan switch
        {
            AccountPlan account => await BuildAccountUsageAsync(userId, account, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountPlanOutcome> ReadAccountPlanAsync(string userId, CancellationToken cancellationToken)
    {
        var billing = await ReadAccountBillingAsync(userId, cancellationToken);
        return billing switch
        {
            AccountBilling account => new AccountPlan(account.Subscription, account.Effective),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private readonly union ProjectUsagesOutcome(List<ProjectUsageResponse>, BillingStorageError);

    private async ValueTask<AccountUsageOutcome> BuildAccountUsageAsync(
        string userId,
        AccountPlan account,
        CancellationToken cancellationToken)
    {
        var period = CurrentPeriod();
        var projects = await ListCustomerProjectIdsAsync(userId, cancellationToken);
        if (projects is not string[] projectIds)
        {
            return projects is BillingStorageError projectFailure ? projectFailure : new BillingStorageError("Project listing failed.");
        }

        var usages = await BuildProjectUsagesAsync(projectIds, account, period, cancellationToken);
        return usages switch
        {
            List<ProjectUsageResponse> items => new AccountUsageResponse(
                userId,
                period,
                account.Subscription.PlanSlug,
                account.Effective.Slug,
                account.Subscription.Status,
                projectIds.Length,
                items.Sum(static item => item.DatabasesCount),
                items.Sum(static item => item.BucketsCount),
                items.Sum(static item => item.ObjectsCount),
                items.Sum(static item => item.ApiKeysCount),
                items.Sum(static item => item.ObjectBytes),
                items.Sum(static item => item.DatabaseBytes),
                items.Sum(static item => item.BackupBytes),
                items.Sum(static item => item.StorageBytes) + ReservedBytes(userId),
                items.Sum(static item => item.MonthlyRequests),
                account.Effective.Limits,
                items)
            {
                EstimatedMonthlyCostCents = EstimateMonthlyCost(account.Effective, items),
            },
            BillingStorageError s => s,
        };
    }

    private static long? EstimateMonthlyCost(PlanInfo plan, List<ProjectUsageResponse> items)
    {
        if (plan is not { PerMillionRequestsCents: { } requests, PerGiBMonthCents: { } storage })
        {
            return null;
        }

        var usage = items.Sum(item => item.MonthlyRequests * (decimal)requests / 1_000_000m
            + item.StorageBytes * (decimal)storage / 1_073_741_824m);
        return plan.MonthlyPriceCents + (long)decimal.Round(usage, 0, MidpointRounding.AwayFromZero);
    }

    private async ValueTask<ProjectUsagesOutcome> BuildProjectUsagesAsync(
        string[] projectIds,
        AccountPlan account,
        string period,
        CancellationToken cancellationToken)
    {
        var storage = await storageMeter.MeasureAsync(projectIds, cancellationToken);
        if (storage is not IReadOnlyDictionary<string, ProjectStorage> measured)
        {
            return storage is BillingStorageError storageFailure ? storageFailure : new BillingStorageError("Storage measurement failed.");
        }

        var apiKeys = await SumByProjectAsync(ApiKeysCol, projectIds, static filter => filter, new AggregateMetric("total", AggregateFunction.Count), cancellationToken);
        if (apiKeys is not Dictionary<string, long> keyCounts)
        {
            return apiKeys is BillingStorageError keyFailure ? keyFailure : new BillingStorageError("API key count failed.");
        }

        var requests = await SumRequestsByProjectAsync(projectIds, period, cancellationToken);
        if (requests is not Dictionary<string, long> requestCounts)
        {
            return requests is BillingStorageError requestFailure ? requestFailure : new BillingStorageError("Request count failed.");
        }

        var personal = await PersonalProjectAsync(account.Subscription.UserId, cancellationToken);
        var personalId = personal switch
        {
            string id => id,
            BillingNotFound => null,
            BillingStorageError => null,
        };
        if (personal is BillingStorageError error)
        {
            return error;
        }

        var items = new List<ProjectUsageResponse>(projectIds.Length);
        foreach (var projectId in projectIds)
        {
            var project = measured[projectId];
            items.Add(new ProjectUsageResponse(
                projectId,
                period,
                account.Subscription.PlanSlug,
                ToInt(project.Databases.DatabaseCount),
                ToInt(project.Files.BucketCount),
                ToInt(project.Files.ObjectCount),
                project.TotalBytes,
                ToInt(keyCounts.GetValueOrDefault(projectId)),
                requestCounts.GetValueOrDefault(projectId),
                personalId == projectId ? account.Effective.Limits with { MaxMembersPerProject = 0 } : account.Effective.Limits,
                account.Subscription.Status,
                account.Effective.Slug,
                project.Files.TotalBytes,
                project.Databases.DatabaseBytes,
                project.Databases.BackupBytes));
        }

        return items;
    }

    private async ValueTask<GroupedTotalsOutcome> SumRequestsByProjectAsync(string[] projectIds, string period, CancellationToken cancellationToken)
    {
        var current = await SumPeriodRequestsAsync(UsageRequestsCol, projectIds, period, cancellationToken);
        return current switch
        {
            Dictionary<string, long> counts => await AddLegacyRequestsAsync(counts, projectIds, period, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<GroupedTotalsOutcome> AddLegacyRequestsAsync(
        Dictionary<string, long> counts,
        string[] projectIds,
        string period,
        CancellationToken cancellationToken)
    {
        var legacy = await SumPeriodRequestsAsync(LegacyUsageCol, projectIds, period, cancellationToken);
        return legacy switch
        {
            Dictionary<string, long> folded => folded.Aggregate(counts, static (sum, entry) =>
            {
                sum[entry.Key] = sum.GetValueOrDefault(entry.Key) + entry.Value;
                return sum;
            }),
            BillingStorageError s => s,
        };
    }

    private ValueTask<GroupedTotalsOutcome> SumPeriodRequestsAsync(string collection, string[] projectIds, string period, CancellationToken cancellationToken) =>
        SumByProjectAsync(
            collection,
            projectIds,
            filter => new FilterNode(FilterOperator.And, Children: [filter, Eq("period", period)]),
            new AggregateMetric("total", AggregateFunction.Sum, "requests_count"),
            cancellationToken);
}
