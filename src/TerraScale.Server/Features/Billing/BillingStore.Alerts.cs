using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    internal const string OperationsAlertResource = "operations";
    internal const string StorageAlertResource = "storage";

    private readonly record struct UsageAlert(
        string UserId,
        string? ProjectId,
        string ClaimBase,
        string Resource,
        string Period,
        PlanInfo Plan,
        long Used,
        long Limit,
        int Threshold);

    internal async ValueTask CheckRequestAlertAsync(
        string userId, string period, BillingEmailService notices, CancellationToken cancellationToken)
    {
        if (period != CurrentPeriod()
            || discovery.GetPeers().Any(peer => string.CompareOrdinal(config.Node, peer.Node) > 0))
        {
            return;
        }

        if (await ReadAccountPlanAsync(userId, cancellationToken) is AccountPlan { Effective: { Slug: not PlatformPlanSlug } plan })
        {
            var used = await SumAccountRequestsAsync(userId, period, cancellationToken) switch
            {
                long total => total,
                BillingStorageError => 0L,
            };
            if (AlertPercent(plan, used) is { } threshold)
            {
                await ClaimUsageAlertsAsync(
                    new UsageAlert(userId, null, $"{userId}_{period}_{plan.Slug}", OperationsAlertResource, period, plan, used, plan.Limits.MaxMonthlyRequests, threshold),
                    notices,
                    cancellationToken);
            }

            if (await ListUnoverriddenCustomerProjectIdsAsync(userId, cancellationToken) is string[] { Length: > 0 } projects)
            {
                await CheckStorageAlertAsync(userId, null, projects[0], period, plan, notices, cancellationToken);
            }
        }

        await CheckProjectPlanAlertsAsync(userId, period, notices, cancellationToken);
    }

    private async ValueTask CheckProjectPlanAlertsAsync(
        string userId, string period, BillingEmailService notices, CancellationToken cancellationToken)
    {
        if (await LoadProjectPlanOverridesAsync(cancellationToken) is not FrozenDictionary<string, ProjectPlanOverrideRecord> { Count: > 0 } overrides
            || await LoadCachedPlansAsync(cancellationToken) is not CachedPlans plans
            || await ListCustomerProjectIdsAsync(userId, cancellationToken) is not string[] projectIds)
        {
            return;
        }

        foreach (var projectId in projectIds)
        {
            if (!overrides.TryGetValue(projectId, out var grant)
                || ResolveOverridePlanInfo(grant.PlanSlug, plans) is not { Slug: not PlatformPlanSlug } plan)
            {
                continue;
            }

            var used = await SumProjectTotalsAsync([projectId], period, cancellationToken) switch
            {
                RequestTotals totals => totals.Total,
                BillingStorageError => 0L,
            };
            if (AlertPercent(plan, used) is { } threshold)
            {
                await ClaimUsageAlertsAsync(
                    new UsageAlert(userId, projectId, $"{projectId}_{period}_{plan.Slug}", OperationsAlertResource, period, plan, used, plan.Limits.MaxMonthlyRequests, threshold),
                    notices,
                    cancellationToken);
            }

            await CheckStorageAlertAsync(userId, projectId, projectId, period, plan, notices, cancellationToken);
        }
    }

    private async ValueTask CheckStorageAlertAsync(
        string userId,
        string? scopeProjectId,
        string probeProjectId,
        string period,
        PlanInfo plan,
        BillingEmailService notices,
        CancellationToken cancellationToken)
    {
        var measured = await CheckStorageQuotaAsync(userId, probeProjectId, cancellationToken);
        var used = measured switch
        {
            QuotaAvailable available => available.Used,
            PlanLimitExceeded exceeded => exceeded.Used,
            BillingStorageError => 0L,
        };
        var limit = measured switch
        {
            QuotaAvailable available => available.Limit,
            PlanLimitExceeded exceeded => exceeded.Limit,
            BillingStorageError => 0L,
        };
        if (limit is <= 0 or long.MaxValue || ThresholdPercent(used, limit) is not { } threshold)
        {
            return;
        }

        await ClaimUsageAlertsAsync(
            new UsageAlert(userId, scopeProjectId, $"storage_{scopeProjectId ?? userId}_{period}_{plan.Slug}", StorageAlertResource, period, plan, used, limit, threshold),
            notices,
            cancellationToken);
    }

    private async ValueTask ClaimUsageAlertsAsync(UsageAlert alert, BillingEmailService notices, CancellationToken cancellationToken)
    {
        await using var lease = await _budgetGates.AcquireAsync("alert:" + alert.ClaimBase, cancellationToken);
        var prior = await engine.GetDocumentAsync(Db, RequestAlerts, alert.ClaimBase, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc => RequiredLong(doc.Data, "threshold"),
            DocumentNotFound => 0L,
            CollectionNotFound or EngineValidationFailure or StorageFailure => long.MaxValue,
        };
        for (var percent = 80; percent <= alert.Threshold; percent += 10)
        {
            if (percent <= prior)
            {
                continue;
            }

            var claim = FormattableString.Invariant($"{alert.ClaimBase}_{percent}");
            if (await ClaimAlertAsync(alert, claim + "_hook", percent, cancellationToken))
            {
                events.Publish(new UsageThresholdEvent(
                    alert.UserId,
                    alert.ProjectId,
                    alert.Resource,
                    alert.Plan.Slug,
                    percent,
                    alert.Used,
                    alert.Limit,
                    alert.Period,
                    alert.ProjectId is not null,
                    timeProvider.GetUtcNow()));
            }

            if (!notices.IsConfigured || !await ClaimAlertAsync(alert, claim, percent, cancellationToken))
            {
                continue;
            }

            var notice = new UsageNotice(alert.ProjectId, alert.Resource == StorageAlertResource, alert.Period, alert.Plan, percent, alert.Used, alert.Limit);
            switch (await notices.NotifyUsageAsync(alert.UserId, $"requests_{claim}", notice, cancellationToken))
            {
                case BillingEmailsQueued:
                    break;
                case BillingEmailsSkipped or SystemStorageError:
                    LogAlertQueueFailure(logger);
                    await engine.DeleteDocumentAsync(Db, RequestAlerts, claim, cancellationToken: cancellationToken);
                    break;
            }
        }
    }

    private async ValueTask<bool> ClaimAlertAsync(UsageAlert alert, string claim, int percent, CancellationToken cancellationToken)
    {
        var data = BuildObject(writer =>
        {
            writer.WriteString("user_id", alert.UserId);
            writer.WriteString("period", alert.Period);
            writer.WriteString("plan_slug", alert.Plan.Slug);
            writer.WriteNumber("threshold", percent);
        });
        return await engine.InsertDocumentAsync(Db, RequestAlerts, data, claim, cancellationToken) switch
        {
            StoredDocument => true,
            UniqueConstraintFailure => false,
            ForeignKeyFailure or CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => AlertWriteFailed(),
        };
    }

    private bool AlertWriteFailed()
    {
        LogAlertWriteFailure(logger);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not claim a usage alert threshold.")]
    private static partial void LogAlertWriteFailure(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not queue a usage alert email.")]
    private static partial void LogAlertQueueFailure(ILogger logger);
}
