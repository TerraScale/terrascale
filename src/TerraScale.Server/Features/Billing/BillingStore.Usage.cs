using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Backups;

namespace TerraScale.Server.Features.Billing;

public readonly union AccountUsageOutcome(AccountUsageResponse, BillingStorageError);

public sealed partial class BillingStore
{
    private readonly record struct AccountPlan(SubscriptionInfo Subscription, PlanInfo Effective);

    private readonly union AccountPlanOutcome(AccountPlan, BillingStorageError);

    private readonly record struct ObjectTotals(long Count, long Bytes);

    private readonly union ObjectTotalsOutcome(ObjectTotals, BillingStorageError);

    public async ValueTask<ProjectUsageOutcome> GetProjectUsageAsync(
        string projectId,
        string ownerId,
        CancellationToken cancellationToken)
    {
        var plan = await ReadAccountPlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            AccountPlan account => await BuildProjectUsageAsync(projectId, account, CurrentPeriod(), cancellationToken),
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
        var found = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return found switch
        {
            StoredDocument doc when GrantsPaidPlan(RequiredString(doc.Data, "status")) =>
                new AccountPlan(ToSubscriptionInfo(doc), IncludedPlan(doc)),
            StoredDocument doc => await WithFreePlanAsync(ToSubscriptionInfo(doc), cancellationToken),
            BillingNotFound => await WithFreePlanAsync(null, userId, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private ValueTask<AccountPlanOutcome> WithFreePlanAsync(SubscriptionInfo subscription, CancellationToken cancellationToken) =>
        WithFreePlanAsync(subscription, subscription.UserId, cancellationToken);

    private async ValueTask<AccountPlanOutcome> WithFreePlanAsync(
        SubscriptionInfo? subscription,
        string userId,
        CancellationToken cancellationToken)
    {
        var free = await GetPlanBySlugAsync(FreePlanSlug, cancellationToken);
        return free switch
        {
            PlanInfo plan => new AccountPlan(
                subscription ?? new SubscriptionInfo(
                    string.Empty,
                    userId,
                    plan.Slug,
                    plan.Name,
                    ActiveStatus,
                    StripeCustomerId: null,
                    StripeSubscriptionId: null,
                    CurrentPeriodEnd: null,
                    CancelAtPeriodEnd: false,
                    plan.Limits),
                plan),
            BillingNotFound => new BillingStorageError("Default free plan is missing."),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountUsageOutcome> BuildAccountUsageAsync(
        string userId,
        AccountPlan account,
        CancellationToken cancellationToken)
    {
        var period = CurrentPeriod();
        var projects = await ListAllIdsAsync(ProjectsCol, Eq("owner_id", userId), [], cancellationToken);
        if (projects is BillingStorageError projectFailure)
        {
            return projectFailure;
        }

        var projectIds = projects switch
        {
            string[] ids => ids,
            BillingStorageError => [],
        };
        var items = new List<ProjectUsageResponse>(projectIds.Length);
        for (var i = 0; i < projectIds.Length; i++)
        {
            var usage = await BuildProjectUsageAsync(projectIds[i], account, period, cancellationToken);
            BillingStorageError? failure = usage switch
            {
                ProjectUsageResponse response => Collect(items, response),
                BillingStorageError s => s,
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return new AccountUsageResponse(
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
            items);
    }

    private async ValueTask<ProjectUsageOutcome> BuildProjectUsageAsync(
        string projectId,
        AccountPlan account,
        string period,
        CancellationToken cancellationToken)
    {
        var filter = Eq("project_id", projectId);
        var databases = await CountAsync(DatabasesCol, filter, cancellationToken);
        var apiKeys = await CountAsync(ApiKeysCol, filter, cancellationToken);
        var buckets = await ListAllIdsAsync(BucketsCol, filter, [], cancellationToken);
        var bucketIds = buckets switch
        {
            string[] ids => ids,
            BillingStorageError => [],
        };
        var objects = await SumObjectsAsync(bucketIds, cancellationToken);
        var databaseBytes = await SumDatabaseBytesAsync(filter, cancellationToken);
        var backupBytes = await SumFieldAsync(
            BackupStore.BackupsCollection,
            new FilterNode(FilterOperator.And, Children: [filter, Eq("status", BackupStatus.Completed)]),
            "compressed_bytes",
            cancellationToken);
        var requests = await SumProjectRequestsAsync(projectId, period, cancellationToken);
        if (FirstFailure(databases, apiKeys, databaseBytes, backupBytes, requests) is { } countFailure)
        {
            return countFailure;
        }

        if (buckets is BillingStorageError bucketFailure)
        {
            return bucketFailure;
        }

        var totals = objects switch
        {
            ObjectTotals value => value,
            BillingStorageError => new ObjectTotals(0, 0),
        };
        if (objects is BillingStorageError objectFailure)
        {
            return objectFailure;
        }

        var dbBytes = Value(databaseBytes);
        var backups = Value(backupBytes);
        return new ProjectUsageResponse(
            projectId,
            period,
            account.Subscription.PlanSlug,
            ToInt(Value(databases)),
            bucketIds.Length,
            ToInt(totals.Count),
            totals.Bytes + dbBytes + backups,
            ToInt(Value(apiKeys)),
            Value(requests),
            account.Effective.Limits,
            account.Subscription.Status,
            account.Effective.Slug,
            totals.Bytes,
            dbBytes,
            backups);
    }

    private async ValueTask<ObjectTotalsOutcome> SumObjectsAsync(string[] bucketIds, CancellationToken cancellationToken)
    {
        long count = 0;
        long bytes = 0;
        foreach (var chunk in bucketIds.Chunk(QueryLimits.MaxInValues))
        {
            var request = new AggregateRequest(
                Where: new FilterNode(FilterOperator.In, "bucket_id", StringArray(chunk)),
                Metrics:
                [
                    new AggregateMetric("object_count", AggregateFunction.Count),
                    new AggregateMetric("total_bytes", AggregateFunction.Sum, "size_bytes"),
                ]);
            var res = await engine.AggregateAsync(Db, ObjectsCol, request, cancellationToken);
            ObjectTotalsOutcome page = res switch
            {
                AggregateResponse r => new ObjectTotals(AggregateLong(r, "object_count"), AggregateLong(r, "total_bytes")),
                CollectionNotFound nf => Failed(nf),
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
            if (page is BillingStorageError failure)
            {
                return failure;
            }

            var totals = page switch
            {
                ObjectTotals value => value,
                BillingStorageError => new ObjectTotals(0, 0),
            };
            count += totals.Count;
            bytes += totals.Bytes;
        }

        return new ObjectTotals(count, bytes);
    }

    private static BillingStorageError? Collect(List<ProjectUsageResponse> items, ProjectUsageResponse response)
    {
        items.Add(response);
        return null;
    }

    private static long Value(CountOutcome outcome) =>
        outcome switch
        {
            long value => value,
            BillingStorageError => 0,
        };

    private static BillingStorageError? FirstFailure(params ReadOnlySpan<CountOutcome> outcomes)
    {
        foreach (var outcome in outcomes)
        {
            BillingStorageError? failure = outcome switch
            {
                long => null,
                BillingStorageError s => s,
            };
            if (failure is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
