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

        await using var lease = await _budgetGates.AcquireAsync("alert:" + userId, cancellationToken);
        var legacyId = $"{userId}_{period}_{plan.Slug}";
        var prior = await engine.GetDocumentAsync(Db, RequestAlerts, legacyId, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc => RequiredLong(doc.Data, "threshold"),
            DocumentNotFound => 0L,
            CollectionNotFound or EngineValidationFailure or StorageFailure => long.MaxValue,
        };
        if (prior >= threshold)
        {
            return;
        }

        var id = $"{legacyId}_{threshold}";
        var data = BuildObject(writer =>
        {
            writer.WriteString("user_id", userId);
            writer.WriteString("period", period);
            writer.WriteString("plan_slug", plan.Slug);
            writer.WriteNumber("threshold", threshold);
        });
        var saved = await engine.InsertDocumentAsync(Db, RequestAlerts, data, id, cancellationToken);
        if (saved is not StoredDocument)
        {
            if (saved is not UniqueConstraintFailure)
            {
                LogAlertWriteFailure(logger);
            }
            return;
        }

        var sent = await notices.NotifyUsageAsync(userId, $"requests_{id}", period, plan, threshold, used, cancellationToken);
        if (sent is SystemStorageError error)
        {
            await engine.DeleteDocumentAsync(Db, RequestAlerts, id, cancellationToken: cancellationToken);
            LogAlertNotifyFailure(logger, error.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save the request alert threshold before queuing email.")]
    private static partial void LogAlertWriteFailure(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not queue request alert email and rolled back threshold marker: {Reason}")]
    private static partial void LogAlertNotifyFailure(ILogger logger, string reason);
}
