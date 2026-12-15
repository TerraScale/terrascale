using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Analytics;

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
        var month = timeProvider.GetUtcNow();
        var period = PeriodFor(month);
        long? metered = null;
        if ((config.AutomaticUsageBilling || config.PreviewUsageBilling) && account.Effective.Slug == "enterprise"
            && account.Subscription.StripeSubscriptionId is { Length: > 0 } sub)
        {
            var total = await EnterpriseTotalAsync(sub, month, cancellationToken);
            if (total is BillingStorageError error)
            {
                return error;
            }
            if (total is MeterTotal accrued)
            {
                metered = account.Effective.MonthlyPriceCents + accrued.Cents;
            }
        }
        var grant = await ReadStorageGrantAsync(userId, account.Effective, account.Subscription, cancellationToken);
        if (grant is not StorageGrant storage)
        {
            return grant is BillingStorageError grantError ? grantError : new BillingStorageError("Storage authorization unavailable.");
        }

        var billedHours = new StorageHours(0, 0);
        if (storage.Rate > 0)
        {
            var billed = await ProStorageHoursAsync(account.Subscription.StripeSubscriptionId!, period, cancellationToken);
            if (billed is not StorageHours hours)
            {
                return billed is BillingStorageError billedError ? billedError : new BillingStorageError("Storage meter unavailable.");
            }

            billedHours = hours;
        }

        return await ListCustomerProjectIdsAsync(userId, cancellationToken) switch
        {
            string[] ids => await BuildProjectUsagesAsync(ids, account, period, cancellationToken) switch
            {
                List<ProjectUsageResponse> items => await ReadBudgetAsync(userId, period, account.Effective, account.Subscription, cancellationToken) switch
                {
                    BudgetState state => AccountTotals(userId, account, period, items, state, metered, storage, billedHours, month),
                    BillingStorageError failure => failure,
                },
                BillingStorageError error => error,
            },
            BillingStorageError failure => failure,
        };
    }

    private AccountUsageResponse AccountTotals(
        string userId, AccountPlan account, string period, List<ProjectUsageResponse> items, BudgetState state, long? metered,
        StorageGrant storage, StorageHours billedHours, DateTimeOffset month)
    {
        var requests = items.Sum(static item => item.MonthlyRequests);
        var stored = items.Sum(static item => item.StorageBytes);
        var reserved = ReservedBytes(userId);
        var storageCharge = StorageExactCents(billedHours.RatedByteHours, month);
        var pro = state.Cap > 0 || storage.ExtraGiB > 0 || storageCharge > 0;
        return new AccountUsageResponse(
            userId,
            period,
            account.Subscription.PlanSlug,
            account.Effective.Slug,
            account.Subscription.Status,
            items.Count,
            items.Sum(static item => item.DatabasesCount),
            items.Sum(static item => item.BucketsCount),
            items.Sum(static item => item.ObjectsCount),
            items.Sum(static item => item.ApiKeysCount),
            items.Sum(static item => item.ObjectBytes),
            items.Sum(static item => item.DatabaseBytes),
            items.Sum(static item => item.BackupBytes),
            stored + reserved,
            requests,
            account.Effective.Limits,
            items)
        {
            MonthlyRowsRead = items.Sum(static item => item.MonthlyRowsRead),
            MonthlyRowsWritten = items.Sum(static item => item.MonthlyRowsWritten),
            MonthlyFrames = items.Sum(static item => item.MonthlyFrames),
            MonthlyBytesIn = items.Sum(static item => item.MonthlyBytesIn),
            MonthlyBytesOut = items.Sum(static item => item.MonthlyBytesOut),
            RequestAlertPercent = AlertPercent(account.Effective, requests),
            RequestBudget = state.Estimate(requests),
            StorageBudget = storage.Rate > 0 ? BuildStorageBudget(account.Effective, storage, stored, reserved, billedHours, month) : null,
            EstimatedMonthlyCostCents = pro
                ? account.Effective.MonthlyPriceCents
                    + (long)decimal.Round(state.Exact(requests) + storageCharge, 0, MidpointRounding.AwayFromZero)
                : metered ?? EstimateMonthlyCost(account.Effective, items),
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

        var apiKeys = await SumAcrossProjectsAsync(ApiKeysCol, projectIds, static filter => filter, new AggregateMetric("total", AggregateFunction.Count), cancellationToken);
        if (apiKeys is not Dictionary<string, long> keyCounts)
        {
            return apiKeys is BillingStorageError keyFailure ? keyFailure : new BillingStorageError("API key count failed.");
        }

        var traffic = await MonthlyTrafficAsync(projectIds, period, cancellationToken);
        if (traffic is not Dictionary<string, OriginUsage> byProject)
        {
            return traffic is BillingStorageError errorResult ? errorResult : new BillingStorageError("Usage measurement failed.");
        }

        var items = new List<ProjectUsageResponse>(projectIds.Length);
        foreach (var projectId in projectIds)
        {
            var project = measured[projectId];
            var usage = byProject.GetValueOrDefault(projectId);
            items.Add(new ProjectUsageResponse(
                projectId,
                period,
                account.Subscription.PlanSlug,
                ToInt(project.Databases.DatabaseCount),
                ToInt(project.Files.BucketCount),
                ToInt(project.Files.ObjectCount),
                project.TotalBytes,
                ToInt(keyCounts.GetValueOrDefault(projectId)),
                usage.Requests,
                account.Effective.Limits,
                account.Subscription.Status,
                account.Effective.Slug,
                project.Files.TotalBytes,
                project.Databases.DatabaseBytes,
                project.Databases.BackupBytes)
            {
                MonthlyRowsRead = usage.RowsRead,
                MonthlyRowsWritten = usage.RowsWritten,
                MonthlyFrames = usage.Frames,
                MonthlyBytesIn = usage.BytesIn,
                MonthlyBytesOut = usage.BytesOut,
            });
        }

        return items;
    }

    private readonly union MonthlyTrafficOutcome(Dictionary<string, OriginUsage>, BillingStorageError);

    private async ValueTask<MonthlyTrafficOutcome> MonthlyTrafficAsync(string[] projectIds, string period, CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, OriginUsage>(StringComparer.Ordinal);
        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var request = new AggregateRequest(
                Where: new FilterNode(FilterOperator.And, Children: [new FilterNode(FilterOperator.In, "project_id", StringArray(chunk)), Eq("period", period)]),
                GroupBy: ["project_id"],
                Metrics: [
                    new AggregateMetric("requests", AggregateFunction.Sum, "requests_count"),
                    new AggregateMetric("rows_read", AggregateFunction.Sum, "rows_read"),
                    new AggregateMetric("rows_written", AggregateFunction.Sum, "rows_written"),
                    new AggregateMetric("frames", AggregateFunction.Sum, "frames"),
                    new AggregateMetric("bytes_in", AggregateFunction.Sum, "bytes_in"),
                    new AggregateMetric("bytes_out", AggregateFunction.Sum, "bytes_out"),
                ]);
            var response = await engine.AggregateAsync(Db, UsageRequestsCol, request, cancellationToken);
            var error = response switch
            {
                AggregateResponse => (BillingStorageError?)null,
                CollectionNotFound nf => Failed(nf),
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
            if (error is { } failure)
            {
                return failure;
            }

            if (response is AggregateResponse result)
            {
                foreach (var row in result.Rows)
                {
                    if (OptionalString(row, "project_id") is { } id)
                    {
                        totals[id] = new OriginUsage(OptionalLong(row, "requests") ?? 0,
                            OptionalLong(row, "rows_read") ?? 0, OptionalLong(row, "rows_written") ?? 0,
                            OptionalLong(row, "frames") ?? 0, OptionalLong(row, "bytes_in") ?? 0, OptionalLong(row, "bytes_out") ?? 0);
                    }
                }
            }
        }

        var legacy = await SumPeriodRequestsAsync(LegacyUsageCol, projectIds, period, cancellationToken);
        return legacy switch
        {
            Dictionary<string, long> folded => folded.Aggregate(totals, static (sum, entry) =>
            {
                var usage = sum.GetValueOrDefault(entry.Key);
                sum[entry.Key] = usage with { Requests = usage.Requests + entry.Value };
                return sum;
            }),
            BillingStorageError s => s,
        };
    }

    private ValueTask<GroupedTotalsOutcome> SumPeriodRequestsAsync(string collection, string[] projectIds, string period, CancellationToken cancellationToken, string groupBy = "project_id") =>
        SumAcrossProjectsAsync(
            collection,
            projectIds,
            filter => new FilterNode(FilterOperator.And, Children: [filter, Eq("period", period)]),
            new AggregateMetric("total", AggregateFunction.Sum, "requests_count"),
            cancellationToken, groupBy);
}
