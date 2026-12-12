using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    internal async ValueTask CheckRequestAlertAsync(
        string userId, string period, BillingEmailService notices, CancellationToken cancellationToken)
    {
        if (period != CurrentPeriod())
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

        var id = $"{userId}_{period}_{plan.Slug}";
        var prior = await engine.GetDocumentAsync(Db, RequestAlerts, id, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc => RequiredLong(doc.Data, "threshold"),
            DocumentNotFound => 0L,
            CollectionNotFound or EngineValidationFailure or StorageFailure => long.MaxValue,
        };
        if (prior >= threshold)
        {
            return;
        }

        var queued = await notices.NotifyUsageAsync(userId, $"requests_{id}_{threshold}", period, plan, threshold, used, cancellationToken) switch
        {
            BillingEmailsQueued => true,
            BillingEmailsSkipped or SystemStorageError => false,
        };
        if (!queued)
        {
            return;
        }

        var data = BuildObject(writer =>
        {
            writer.WriteString("user_id", userId);
            writer.WriteString("period", period);
            writer.WriteString("plan_slug", plan.Slug);
            writer.WriteNumber("threshold", threshold);
        });
        var saved = prior == 0
            ? await engine.InsertDocumentAsync(Db, RequestAlerts, data, id, cancellationToken)
            : await engine.UpdateDocumentAsync(Db, RequestAlerts, id, data, partial: true, cancellationToken: cancellationToken);
        var recorded = saved switch
        {
            StoredDocument or UniqueConstraintFailure => true,
            ForeignKeyFailure or CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => false,
        };
        if (!recorded)
        {
            LogAlertWriteFailure(logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save the request alert threshold after queuing email.")]
    private static partial void LogAlertWriteFailure(ILogger logger);
}
