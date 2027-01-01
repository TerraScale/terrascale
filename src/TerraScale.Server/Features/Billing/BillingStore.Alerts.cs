using System.Collections.Frozen;
using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    internal const string OperationsAlertResource = "operations";
    internal const string StorageAlertResource = "storage";
    private const int AlertRearmPoints = 5;
    private static readonly TimeSpan SameStorageMailAfter = TimeSpan.FromDays(7);
    private static readonly TimeSpan FullStorageMailAfter = TimeSpan.FromHours(24);

    private readonly record struct UsageAlert(
        string UserId,
        string? ProjectId,
        string StateId,
        string Resource,
        string Period,
        PlanInfo Plan,
        long Used,
        long Limit);

    private readonly record struct AlertState(string Period, string PlanSlug, int Level, long Sent, string Mailed);

    private static readonly AlertState UnreadableAlertState = new(string.Empty, string.Empty, -1, -1, string.Empty);

    internal async ValueTask CheckRequestAlertAsync(
        string userId, string period, BillingEmailService notices, CancellationToken cancellationToken)
    {
        if (period != CurrentPeriod()
            || discovery.GetPeers().Any(peer => string.CompareOrdinal(config.Node, peer.Node) > 0))
        {
            return;
        }

        if (await ReadAccountPlanAsync(userId, cancellationToken) is AccountPlan { Effective: { Slug: not PlatformPlanSlug } plan } account)
        {
            if (OperationAlertLimit(plan) is { } requestLimit
                && await SumAccountRequestsAsync(userId, period, cancellationToken) is long used)
            {
                await EvaluateAlertAsync(
                    new UsageAlert(userId, null, $"usage_ops_{userId}", OperationsAlertResource, period, plan, used, requestLimit),
                    notices,
                    cancellationToken);
            }

            if (await StorageLimitAsync(userId, plan, account.Subscription, account.UsageEligible, cancellationToken) is long cap and > 0 and < long.MaxValue
                && await SumOwnerStorageBreakdownAsync(userId, cancellationToken) is StorageBreakdownBytes stored)
            {
                await EvaluateAlertAsync(
                    new UsageAlert(userId, null, $"usage_storage_{userId}", StorageAlertResource, period, plan, stored.Total, cap),
                    notices,
                    cancellationToken);
            }
        }

        await CheckProjectPlanAlertsAsync(userId, period, notices, cancellationToken);
    }

    private static long? OperationAlertLimit(PlanInfo plan) =>
        plan is { Slug: "free" or "hobby" or "pro", Limits.MaxMonthlyRequests: > 0 and var limit } ? limit : null;

    private async ValueTask CheckProjectPlanAlertsAsync(
        string userId, string period, BillingEmailService notices, CancellationToken cancellationToken)
    {
        if (await LoadProjectPlanOverridesAsync(cancellationToken) is not FrozenDictionary<string, ProjectPlanOverrideRecord> { Count: > 0 } overrides
            || await LoadCachedPlansAsync(cancellationToken) is not CachedPlans plans
            || await OwnedOverrideProjectsAsync(userId, overrides, cancellationToken) is not string[] { Length: > 0 } projectIds)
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

            if (OperationAlertLimit(plan) is { } requestLimit
                && await SumProjectTotalsAsync([projectId], period, cancellationToken) is RequestTotals totals)
            {
                await EvaluateAlertAsync(
                    new UsageAlert(userId, projectId, $"usage_ops_{projectId}", OperationsAlertResource, period, plan, totals.Total, requestLimit),
                    notices,
                    cancellationToken);
            }

            if (plan.Limits.MaxStorageBytes is > 0 and < long.MaxValue
                && await MeasureSingleProjectStorageAsync(projectId, cancellationToken) is StorageBreakdownBytes stored)
            {
                await EvaluateAlertAsync(
                    new UsageAlert(userId, projectId, $"usage_storage_{projectId}", StorageAlertResource, period, plan, stored.Total, plan.Limits.MaxStorageBytes),
                    notices,
                    cancellationToken);
            }
        }
    }

    private async ValueTask<IdListOutcome> OwnedOverrideProjectsAsync(
        string userId, FrozenDictionary<string, ProjectPlanOverrideRecord> overrides, CancellationToken cancellationToken)
    {
        List<string> owned = [];
        foreach (var projectId in overrides.Keys)
        {
            if (!systemStore.TryGetCachedProject(projectId, out var project))
            {
                return await ListCustomerProjectIdsAsync(userId, cancellationToken) switch
                {
                    string[] ids => ids.Where(overrides.ContainsKey).ToArray(),
                    BillingStorageError error => error,
                };
            }

            if (string.Equals(project.OwnerId, userId, StringComparison.Ordinal))
            {
                owned.Add(projectId);
            }
        }

        return owned.ToArray();
    }

    private async ValueTask EvaluateAlertAsync(UsageAlert alert, BillingEmailService notices, CancellationToken cancellationToken)
    {
        var level = ThresholdPercent(alert.Used, alert.Limit) ?? 0;
        await using var lease = await _budgetGates.AcquireAsync("alert:" + alert.StateId, cancellationToken);
        var state = await engine.GetDocumentAsync(Db, RequestAlerts, alert.StateId, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc => new AlertState(
                OptionalString(doc.Data, "period") ?? string.Empty,
                OptionalString(doc.Data, "plan_slug") ?? string.Empty,
                (int)(OptionalLong(doc.Data, "threshold") ?? 0),
                OptionalLong(doc.Data, "sent") ?? 0,
                OptionalString(doc.Data, "mailed") ?? string.Empty),
            CollectionNotFound or DocumentNotFound => (AlertState?)null,
            EngineValidationFailure or StorageFailure => UnreadableAlertState,
        };
        if (state == UnreadableAlertState)
        {
            LogAlertWriteFailure(logger);
            return;
        }

        if (state is not { } current)
        {
            await SaveAlertStateAsync(alert, level, 0, string.Empty, cancellationToken);
            return;
        }

        var prior = current.PlanSlug == alert.Plan.Slug && (alert.Resource == StorageAlertResource || current.Period == alert.Period)
            ? current.Level
            : 0;
        var mailed = current.PlanSlug == alert.Plan.Slug && current.Period == alert.Period ? current.Mailed : string.Empty;
        if (level > prior)
        {
            await SendAlertAsync(alert, level, current.Sent + 1, mailed, notices, cancellationToken);
        }
        else if (level < prior && alert.Used * 100m < (prior - AlertRearmPoints) * (decimal)alert.Limit)
        {
            await SaveAlertStateAsync(alert, level, current.Sent, mailed, cancellationToken);
        }
    }

    private async ValueTask SendAlertAsync(UsageAlert alert, int level, long sent, string mailed, BillingEmailService notices, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var marks = mailed.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(static mark => mark.Split('@'))
            .Select(static mark => (Level: int.Parse(mark[0], CultureInfo.InvariantCulture), At: long.Parse(mark[1], CultureInfo.InvariantCulture)))
            .ToArray();
        var repeats = alert.Resource == StorageAlertResource
            && marks.Any(mark => mark.Level == level && now - DateTimeOffset.FromUnixTimeSeconds(mark.At) < (level == 100 ? FullStorageMailAfter : SameStorageMailAfter));
        if (notices.IsConfigured && !repeats)
        {
            var projectName = alert.ProjectId is { } projectId && systemStore.TryGetCachedProject(projectId, out var project) ? project.Name : null;
            var notice = new UsageNotice(
                alert.ProjectId,
                projectName,
                systemStore.TryIsKnownPlatformOwner(alert.UserId),
                alert.Resource == StorageAlertResource,
                alert.Period,
                alert.Plan,
                level,
                alert.Used,
                alert.Limit);
            switch (await notices.NotifyUsageAsync(alert.UserId, FormattableString.Invariant($"{alert.StateId}_{sent}"), notice, cancellationToken))
            {
                case BillingEmailsQueued:
                    mailed = string.Join(' ', marks.Where(mark => mark.Level > level).Append((Level: level, At: now.ToUnixTimeSeconds()))
                        .Select(static mark => FormattableString.Invariant($"{mark.Level}@{mark.At}")));
                    break;
                case BillingEmailsSkipped:
                    break;
                case SystemStorageError:
                    LogAlertQueueFailure(logger);
                    return;
            }
        }

        if (!await SaveAlertStateAsync(alert, level, sent, mailed, cancellationToken))
        {
            return;
        }

        string[] targets = alert.ProjectId is { } scoped
            ? [scoped]
            : await ListUnoverriddenCustomerProjectIdsAsync(alert.UserId, cancellationToken) switch
            {
                string[] ids => ids,
                BillingStorageError => [],
            };

        events.Publish(new UsageThresholdEvent(
            alert.UserId,
            alert.ProjectId,
            alert.Resource,
            alert.Plan.Slug,
            level,
            alert.Used,
            alert.Limit,
            alert.Period,
            alert.ProjectId is not null,
            now,
            targets));
    }

    private async ValueTask<bool> SaveAlertStateAsync(UsageAlert alert, int level, long sent, string mailed, CancellationToken cancellationToken)
    {
        var data = BuildObject(writer =>
        {
            writer.WriteString("user_id", alert.UserId);
            writer.WriteString("resource", alert.Resource);
            writer.WriteString("period", alert.Period);
            writer.WriteString("plan_slug", alert.Plan.Slug);
            writer.WriteNumber("threshold", level);
            writer.WriteNumber("sent", sent);
            writer.WriteString("mailed", mailed);
        });
        return await engine.UpsertDocumentAsync(Db, RequestAlerts, alert.StateId, data, cancellationToken) switch
        {
            StoredDocument => true,
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => AlertWriteFailed(),
        };
    }

    private bool AlertWriteFailed()
    {
        LogAlertWriteFailure(logger);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read or save a usage alert state.")]
    private static partial void LogAlertWriteFailure(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not queue a usage alert email.")]
    private static partial void LogAlertQueueFailure(ILogger logger);
}
