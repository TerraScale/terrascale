using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    internal async ValueTask CheckRequestAlertAsync(
        string userId, string period, BillingEmailService notices, CancellationToken cancellationToken)
    {
        if (period != CurrentPeriod() || !notices.IsConfigured
            || discovery.GetPeers().Any(peer => string.CompareOrdinal(config.Node, peer.Node) > 0))
        {
            return;
        }

        PlanInfo? plan = await ReadAccountPlanAsync(userId, cancellationToken) switch
        {
            AccountPlan account => account.Effective,
            BillingStorageError => null,
        };
        if (plan is not { Slug: "free" or "hobby" or "pro" })
        {
            return;
        }

        var used = await SumAccountRequestsAsync(userId, period, cancellationToken) switch
        {
            long total => total,
            BillingStorageError => 0L,
        };
        if (AlertPercent(plan, used) is not { } threshold)
        {
            return;
        }

        await using var lease = await _budgetGates.AcquireAsync("alert:" + userId, cancellationToken);
        var legacyId = $"{userId}_{period}_{plan.Slug}";
        var prior = await engine.GetDocumentAsync(Db, RequestAlerts, legacyId, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc => RequiredLong(doc.Data, "threshold"),
            DocumentNotFound => 0L,
            CollectionNotFound or EngineValidationFailure or StorageFailure => long.MaxValue,
        };
        for (var percent = 80; percent <= threshold; percent += 10)
        {
            if (percent <= prior)
            {
                continue;
            }

            var claim = FormattableString.Invariant($"{legacyId}_{percent}");
            var data = BuildObject(writer =>
            {
                writer.WriteString("user_id", userId);
                writer.WriteString("period", period);
                writer.WriteString("plan_slug", plan.Slug);
                writer.WriteNumber("threshold", percent);
            });
            switch (await engine.InsertDocumentAsync(Db, RequestAlerts, data, claim, cancellationToken))
            {
                case StoredDocument:
                    break;
                case UniqueConstraintFailure:
                    continue;
                case ForeignKeyFailure or CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure:
                    LogAlertWriteFailure(logger);
                    continue;
            }

            switch (await notices.NotifyUsageAsync(userId, $"requests_{claim}", period, plan, percent, used, cancellationToken))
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not claim a request alert threshold.")]
    private static partial void LogAlertWriteFailure(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not queue a request alert email.")]
    private static partial void LogAlertQueueFailure(ILogger logger);
}
