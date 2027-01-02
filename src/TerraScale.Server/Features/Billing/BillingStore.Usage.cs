using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Analytics;

namespace TerraScale.Server.Features.Billing;

public readonly union AccountUsageOutcome(AccountUsageResponse, BillingStorageError);

public sealed partial class BillingStore
{
    private readonly record struct AccountPlan(SubscriptionInfo Subscription, PlanInfo Effective, bool UsageEligible, string? CapsBlockedReason = null);

    private readonly union AccountPlanOutcome(AccountPlan, BillingStorageError);

    public async ValueTask<ProjectUsageOutcome> GetProjectUsageAsync(
        string projectId,
        string ownerId,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken);
        if (resolved is BillingStorageError resolveError)
        {
            return resolveError;
        }

        var effective = resolved switch
        {
            EffectiveProjectPlan value => value,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var accountPlan = effective.IsProjectOverride || effective.OwnerBilling is null
            ? new AccountPlan(
                new SubscriptionInfo(
                    effective.Plan.Id,
                    ownerId,
                    effective.Plan.Slug,
                    effective.Plan.Name,
                    ActiveStatus,
                    null,
                    null,
                    null,
                    false,
                    effective.Plan.Limits),
                effective.Plan,
                false)
            : new AccountPlan(effective.OwnerBilling.Subscription, effective.OwnerBilling.Effective, EligibleUsage(effective.OwnerBilling));
        var overridesOutcome = await LoadProjectPlanOverridesAsync(cancellationToken);
        if (overridesOutcome is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var plansOutcome = await LoadCachedPlansAsync(cancellationToken);
        if (plansOutcome is BillingStorageError planError)
        {
            return planError;
        }

        var overrides = overridesOutcome switch
        {
            System.Collections.Frozen.FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var plans = plansOutcome switch
        {
            CachedPlans loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        return await BuildProjectUsagesAsync([projectId], accountPlan, CurrentPeriod(), overrides, plans, cancellationToken) switch
        {
            List<ProjectUsageResponse> { Count: 1 } usages => usages[0],
            List<ProjectUsageResponse> => new BillingStorageError($"Usage for project '{projectId}' was not measured."),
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
            AccountBilling account => new AccountPlan(account.Subscription, account.Effective, EligibleUsage(account), CapsBlockedReason(account)),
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
        var overridesOutcome = await LoadProjectPlanOverridesAsync(cancellationToken);
        if (overridesOutcome is BillingStorageError overrideError)
        {
            return overrideError;
        }

        var plansOutcome = await LoadCachedPlansAsync(cancellationToken);
        if (plansOutcome is BillingStorageError planError)
        {
            return planError;
        }

        var overrides = overridesOutcome switch
        {
            System.Collections.Frozen.FrozenDictionary<string, ProjectPlanOverrideRecord> loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var plans = plansOutcome switch
        {
            CachedPlans loaded => loaded,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var idsOutcome = await ListCustomerProjectIdsAsync(userId, cancellationToken);
        Task<ProjectStorageOutcome>? storageMeasureTask = idsOutcome is string[] { Length: > 0 } projectIds
            ? storageMeter.MeasureAsync(projectIds, cancellationToken).AsTask()
            : null;

        long? metered = null;
        BillingStorageError? enterpriseError = null;
        if ((config.AutomaticUsageBilling || config.PreviewUsageBilling) && account.Effective.Slug == "enterprise"
            && account.Subscription.StripeSubscriptionId is { Length: > 0 } sub)
        {
            var total = await EnterpriseTotalAsync(sub, month, cancellationToken);
            if (total is BillingStorageError error)
            {
                enterpriseError = error;
            }
            else if (total is MeterTotal accrued)
            {
                metered = account.Effective.MonthlyPriceCents + accrued.Cents;
            }
        }

        StorageGrant storage = default;
        BillingStorageError? grantError = null;
        var billedHours = new StorageHours(0, 0);
        BillingStorageError? billedError = null;
        if (enterpriseError is null)
        {
            var grant = await ReadStorageGrantAsync(userId, account.Effective, account.Subscription, account.UsageEligible, settlement: true, cancellationToken);
            if (grant is StorageGrant resolvedGrant)
            {
                storage = resolvedGrant;
                if (storage.Rate > 0)
                {
                    var billed = await ProStorageHoursAsync(account.Subscription.StripeSubscriptionId!, period, cancellationToken);
                    if (billed is StorageHours hours)
                    {
                        billedHours = hours;
                    }
                    else
                    {
                        billedError = billed is BillingStorageError e ? e : new BillingStorageError("Storage meter unavailable.");
                    }
                }
            }
            else
            {
                grantError = grant is BillingStorageError e ? e : new BillingStorageError("Storage authorization unavailable.");
            }
        }

        GroupedTotalsOutcome? apiKeys = null;
        MonthlyTrafficOutcome? traffic = null;
        BudgetReadOutcome? budget = null;
        CountOutcome? accountRequests = null;
        if (enterpriseError is null && grantError is null && billedError is null && idsOutcome is string[] ids)
        {
            var keysOk = true;
            var trafficOk = true;
            if (ids.Length > 0)
            {
                var keysRes = await SumAcrossProjectsAsync(ApiKeysCol, ids, static filter => filter, new AggregateMetric("total", AggregateFunction.Count), cancellationToken);
                apiKeys = keysRes;
                keysOk = keysRes is Dictionary<string, long>;
                if (keysOk)
                {
                    var trafficRes = await MonthlyTrafficAsync(ids, period, cancellationToken);
                    traffic = trafficRes;
                    trafficOk = trafficRes is Dictionary<string, OriginUsage>;
                }
            }

            if (ids.Length == 0 || (keysOk && trafficOk))
            {
                budget = await ReadBudgetAsync(userId, period, account.Effective, account.Subscription, account.UsageEligible, settlement: true, cancellationToken);
                if (budget is BudgetState)
                {
                    accountRequests = await SumAccountRequestsAsync(userId, period, cancellationToken);
                }
            }
        }

        ProjectStorageOutcome? measuredOutcome = storageMeasureTask is not null ? await storageMeasureTask : null;

        if (enterpriseError is not null)
        {
            return enterpriseError.Value;
        }

        if (grantError is not null)
        {
            return grantError.Value;
        }

        if (billedError is not null)
        {
            return billedError.Value;
        }

        if (idsOutcome is BillingStorageError idsError)
        {
            return idsError;
        }

        var resolvedIds = idsOutcome switch
        {
            string[] list => list,
            BillingStorageError => throw new InvalidOperationException(),
        };
        List<ProjectUsageResponse> items;
        if (resolvedIds.Length == 0)
        {
            items = [];
        }
        else
        {
            if (measuredOutcome is not { } storageVal)
            {
                return new BillingStorageError("Storage measurement failed.");
            }

            if (storageVal is not IReadOnlyDictionary<string, ProjectStorage> measured)
            {
                return storageVal is BillingStorageError storageFailure
                    ? storageFailure
                    : new BillingStorageError("Storage measurement failed.");
            }

            if (apiKeys is not { } apiKeysVal)
            {
                return new BillingStorageError("API key count failed.");
            }

            if (apiKeysVal is not Dictionary<string, long> keyCounts)
            {
                return apiKeysVal is BillingStorageError keyFailure
                    ? keyFailure
                    : new BillingStorageError("API key count failed.");
            }

            if (traffic is not { } trafficVal)
            {
                return new BillingStorageError("Usage measurement failed.");
            }

            if (trafficVal is not Dictionary<string, OriginUsage> byProject)
            {
                return trafficVal is BillingStorageError errorResult
                    ? errorResult
                    : new BillingStorageError("Usage measurement failed.");
            }

            items = AssembleProjectUsages(resolvedIds, account, period, measured, keyCounts, byProject, overrides, plans);
        }

        if (budget is not { } budgetVal)
        {
            return new BillingStorageError("Operation budget unavailable.");
        }

        return budgetVal switch
        {
            BudgetState state => accountRequests is { } requestsVal
                ? requestsVal switch
                {
                    long requests => AccountTotals(userId, account, period, items, state, metered, storage, billedHours, month, requests),
                    BillingStorageError error => error,
                }
                : new BillingStorageError("Account operation count unavailable."),
            BillingStorageError failure => failure,
        };
    }

    private AccountUsageResponse AccountTotals(
        string userId, AccountPlan account, string period, List<ProjectUsageResponse> items, BudgetState state, long? metered,
        StorageGrant storage, StorageHours billedHours, DateTimeOffset month, long requests)
    {
        var databasesCount = 0;
        var bucketsCount = 0;
        var objectsCount = 0;
        var apiKeysCount = 0;
        var objectBytes = 0L;
        var functionCodeBytes = 0L;
        var appStorageBytes = 0L;
        var databaseBytes = 0L;
        var backupBytes = 0L;
        var stored = 0L;
        var rowsRead = 0L;
        var rowsWritten = 0L;
        var frames = 0L;
        var bytesIn = 0L;
        var bytesOut = 0L;
        var isPlatformAccount = string.Equals(account.Effective.Slug, PlatformPlanSlug, StringComparison.Ordinal);
        var accountStored = 0L;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            databasesCount += item.DatabasesCount;
            bucketsCount += item.BucketsCount;
            objectsCount += item.ObjectsCount;
            apiKeysCount += item.ApiKeysCount;
            objectBytes += item.ObjectBytes;
            functionCodeBytes += item.FunctionCodeBytes;
            appStorageBytes += item.AppStorageBytes;
            databaseBytes += item.DatabaseBytes;
            backupBytes += item.BackupBytes;
            stored += item.StorageBytes;
            if (isPlatformAccount || !item.PlanOverride)
            {
                accountStored += item.StorageBytes;
            }
            rowsRead += item.MonthlyRowsRead;
            rowsWritten += item.MonthlyRowsWritten;
            frames += item.MonthlyFrames;
            bytesIn += item.MonthlyBytesIn;
            bytesOut += item.MonthlyBytesOut;
        }

        var effectiveRequests = isPlatformAccount ? items.Sum(static item => item.MonthlyRequests) : requests;
        var reserved = isPlatformAccount ? 0L : ReservedBytes(userId);
        var storageCharge = StorageExactCents(billedHours.RatedByteHours, month);
        var pro = state.Cap > 0 || storage.ExtraGiB > 0 || storageCharge > 0;
        return new AccountUsageResponse(
            userId,
            period,
            account.Subscription.PlanSlug,
            account.Effective.Slug,
            account.Subscription.Status,
            items.Count,
            databasesCount,
            bucketsCount,
            objectsCount,
            apiKeysCount,
            objectBytes,
            databaseBytes,
            backupBytes,
            accountStored + reserved,
            effectiveRequests,
            account.Effective.Limits,
            items)
        {
            FunctionCodeBytes = functionCodeBytes,
            AppStorageBytes = appStorageBytes,
            MonthlyRowsRead = rowsRead,
            MonthlyRowsWritten = rowsWritten,
            MonthlyFrames = frames,
            MonthlyBytesIn = bytesIn,
            MonthlyBytesOut = bytesOut,
            RequestAlertPercent = AlertPercent(account.Effective, effectiveRequests),
            StorageAlertPercent = isPlatformAccount ? null : ThresholdPercent(accountStored, storage.Limit),
            RequestBudget = state.Estimate(effectiveRequests),
            SpendingCapsBlockedReason = account.CapsBlockedReason,
            StorageBudget = storage.Rate > 0 ? BuildStorageBudget(account.Effective, storage, accountStored, reserved, billedHours, month) : null,
            EstimatedMonthlyCostCents = isPlatformAccount
                ? null
                : pro
                    ? account.Effective.MonthlyPriceCents
                        + (long)decimal.Round(state.Exact(effectiveRequests) + storageCharge, 0, MidpointRounding.AwayFromZero)
                    : metered ?? EstimateMonthlyCost(account.Effective, items),
        };
    }

    private static long? EstimateMonthlyCost(PlanInfo plan, List<ProjectUsageResponse> items)
    {
        if (plan is not { PerMillionRequestsCents: { } requests, PerGiBMonthCents: { } storage })
        {
            return null;
        }

        var usage = 0m;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            usage += item.MonthlyRequests * (decimal)requests / 1_000_000m
                + item.StorageBytes * (decimal)storage / 1_073_741_824m;
        }

        return plan.MonthlyPriceCents + (long)decimal.Round(usage, 0, MidpointRounding.AwayFromZero);
    }

    private async ValueTask<ProjectUsagesOutcome> BuildProjectUsagesAsync(
        string[] projectIds,
        AccountPlan account,
        string period,
        System.Collections.Frozen.FrozenDictionary<string, ProjectPlanOverrideRecord> overrides,
        CachedPlans plans,
        CancellationToken cancellationToken)
    {
        if (projectIds.Length == 0)
        {
            return new List<ProjectUsageResponse>();
        }

        var storageTask = storageMeter.MeasureAsync(projectIds, cancellationToken).AsTask();
        var apiKeys = await SumAcrossProjectsAsync(ApiKeysCol, projectIds, static filter => filter, new AggregateMetric("total", AggregateFunction.Count), cancellationToken);
        MonthlyTrafficOutcome? traffic = apiKeys is Dictionary<string, long>
            ? await MonthlyTrafficAsync(projectIds, period, cancellationToken)
            : null;
        var storage = await storageTask;
        if (storage is not IReadOnlyDictionary<string, ProjectStorage> measured)
        {
            return storage is BillingStorageError storageFailure ? storageFailure : new BillingStorageError("Storage measurement failed.");
        }

        if (apiKeys is not Dictionary<string, long> keyCounts)
        {
            return apiKeys is BillingStorageError keyFailure ? keyFailure : new BillingStorageError("API key count failed.");
        }

        if (traffic is not { } trafficVal)
        {
            return new BillingStorageError("Usage measurement failed.");
        }

        if (trafficVal is not Dictionary<string, OriginUsage> byProject)
        {
            return trafficVal is BillingStorageError errorResult ? errorResult : new BillingStorageError("Usage measurement failed.");
        }

        return AssembleProjectUsages(projectIds, account, period, measured, keyCounts, byProject, overrides, plans);
    }

    private static List<ProjectUsageResponse> AssembleProjectUsages(
        string[] projectIds,
        AccountPlan account,
        string period,
        IReadOnlyDictionary<string, ProjectStorage> measured,
        Dictionary<string, long> keyCounts,
        Dictionary<string, OriginUsage> byProject,
        System.Collections.Frozen.FrozenDictionary<string, ProjectPlanOverrideRecord> overrides,
        CachedPlans plans)
    {
        var items = new List<ProjectUsageResponse>(projectIds.Length);
        for (var i = 0; i < projectIds.Length; i++)
        {
            var projectId = projectIds[i];
            var project = measured[projectId];
            var usage = byProject.GetValueOrDefault(projectId);
            var overridePlan = overrides.TryGetValue(projectId, out var grant)
                ? ResolveOverridePlanInfo(grant.PlanSlug, plans)
                : null;
            var isOverride = overridePlan is not null;
            var planSlug = overridePlan?.Slug ?? account.Subscription.PlanSlug;
            var effectiveSlug = overridePlan?.Slug ?? account.Effective.Slug;
            var limits = overridePlan?.Limits ?? account.Effective.Limits;
            var status = isOverride ? ActiveStatus : account.Subscription.Status;
            items.Add(new ProjectUsageResponse(
                projectId,
                period,
                planSlug,
                ToInt(project.Databases.DatabaseCount),
                ToInt(project.Files.BucketCount),
                ToInt(project.Files.ObjectCount),
                project.TotalBytes,
                ToInt(keyCounts.GetValueOrDefault(projectId)),
                usage.Requests,
                limits,
                status,
                effectiveSlug,
                project.Files.TotalBytes - project.Files.FunctionCodeBytes - project.Files.AppStorageBytes,
                project.Databases.DatabaseBytes,
                project.Databases.BackupBytes)
            {
                FunctionCodeBytes = project.Files.FunctionCodeBytes,
                AppStorageBytes = project.Files.AppStorageBytes,
                MonthlyRowsRead = usage.RowsRead,
                MonthlyRowsWritten = usage.RowsWritten,
                MonthlyFrames = usage.Frames,
                MonthlyBytesIn = usage.BytesIn,
                MonthlyBytesOut = usage.BytesOut,
                PlanOverride = isOverride,
                RequestAlertPercent = overridePlan is null ? null : AlertPercent(overridePlan, usage.Requests),
                StorageAlertPercent = overridePlan is null ? null : ThresholdPercent(project.TotalBytes, overridePlan.Limits.MaxStorageBytes),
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

        if (_cache.IsLegacyUsageAbsent)
        {
            return totals;
        }

        var legacy = await SumPeriodRequestsAsync(LegacyUsageCol, projectIds, period, cancellationToken);
        return legacy switch
        {
            Dictionary<string, long> folded => FoldLegacyTraffic(totals, folded),
            BillingStorageError s => s,
        };
    }

    private static Dictionary<string, OriginUsage> FoldLegacyTraffic(
        Dictionary<string, OriginUsage> totals,
        Dictionary<string, long> folded)
    {
        foreach (var entry in folded)
        {
            var usage = totals.GetValueOrDefault(entry.Key);
            totals[entry.Key] = usage with { Requests = usage.Requests + entry.Value };
        }

        return totals;
    }

    private ValueTask<GroupedTotalsOutcome> SumPeriodRequestsAsync(string collection, string[] projectIds, string period, CancellationToken cancellationToken, string groupBy = "project_id") =>
        SumAcrossProjectsAsync(
            collection,
            projectIds,
            filter => new FilterNode(FilterOperator.And, Children: [filter, Eq("period", period)]),
            new AggregateMetric("total", AggregateFunction.Sum, "requests_count"),
            cancellationToken, groupBy);

    private const int UsagePruneBatchSize = 250;
    private const int MaxUsagePruneBatches = 8;
    private const int MaxOpenReviewScan = 100;
    private static readonly string[] ReviewEventAtSelect = ["event_at"];

    public async ValueTask<int> PruneOldUsageRequestsAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var previousMonthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(-1);
        var previousPeriod = PeriodFor(previousMonthStart);
        var cutoffPeriod = PeriodFor(olderThan);
        var effectiveCutoff = string.CompareOrdinal(cutoffPeriod, previousPeriod) < 0 ? cutoffPeriod : previousPeriod;

        var reviews = await engine.QueryAsync(
            Db,
            InvoiceReviewsCol,
            new QueryRequest(Where: Eq("review_status", "pending"), Select: ReviewEventAtSelect, Limit: MaxOpenReviewScan, IncludeTotal: false),
            cancellationToken);
        switch (reviews)
        {
            case QueryResponse openReviews:
                if (openReviews.Items.Count >= MaxOpenReviewScan)
                {
                    return 0;
                }

                for (var i = 0; i < openReviews.Items.Count; i++)
                {
                    if (OptionalDate(openReviews.Items[i].Data, "event_at") is not { } eventAt)
                    {
                        return 0;
                    }

                    var reviewPeriod = PeriodFor(eventAt);
                    if (string.CompareOrdinal(reviewPeriod, effectiveCutoff) < 0)
                    {
                        effectiveCutoff = reviewPeriod;
                    }
                }

                break;
            case CollectionNotFound:
                break;
            case EngineValidationFailure or StorageFailure:
                return 0;
        }

        var filter = new FilterNode(FilterOperator.Lt, "period", BuildElement(writer => writer.WriteStringValue(effectiveCutoff)));
        var removed = 0;
        for (var batch = 0; batch < MaxUsagePruneBatches; batch++)
        {
            var res = await engine.QueryAsync(
                Db,
                UsageRequestsCol,
                new QueryRequest(Where: filter, Select: IdOnlySelect, Limit: UsagePruneBatchSize, IncludeTotal: false),
                cancellationToken);
            var page = res switch
            {
                QueryResponse r => r.Items,
                CollectionNotFound => [],
                EngineValidationFailure => [],
                StorageFailure => [],
            };
            if (page.Count == 0)
            {
                return removed;
            }

            var ids = new string[page.Count];
            for (var i = 0; i < page.Count; i++)
            {
                ids[i] = page[i].Id;
            }

            var deleted = await engine.DeleteManyAsync(
                Db,
                UsageRequestsCol,
                new BulkDeleteRequest(new FilterNode(FilterOperator.In, "id", StringArray(ids))),
                cancellationToken);
            var affected = deleted switch
            {
                BulkWriteResponse response => response.Affected,
                BulkWriteLimitExceeded or CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => -1,
            };
            if (affected <= 0)
            {
                return removed;
            }

            removed += affected;
            if (page.Count < UsagePruneBatchSize)
            {
                return removed;
            }
        }

        return removed;
    }
}
