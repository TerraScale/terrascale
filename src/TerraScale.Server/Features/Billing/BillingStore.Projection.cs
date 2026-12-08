using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private readonly Lock _limitLock = new();
    private readonly HashSet<string> _limitsLogged = new(StringComparer.Ordinal);

    private async ValueTask<string?> WriteProjectionAsync(StoredDocument account, AccountView view, EventRow? row, CancellationToken cancellationToken)
    {
        var advances = row is { } stored && stored.Created > (OptionalLong(account.Data, LastEventCreatedField) ?? long.MinValue);
        if (!advances && !ProjectionDiffers(account, view))
        {
            return null;
        }

        var updated = await engine.UpdateDocumentAsync(
            Db,
            SubscriptionsCol,
            account.Id,
            ProjectionFields(view, advances ? row : null),
            partial: true,
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument => null,
            CollectionNotFound nf => Failed(nf).Message,
            DocumentNotFound dnf => Failed(dnf).Message,
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
    }

    private static bool ProjectionDiffers(StoredDocument account, AccountView view)
    {
        var info = view.Billing.Subscription;
        return (IncludedPlan(account)?.Id ?? OptionalString(account.Data, "plan_id")) != view.ShownPlan.Id
            || OptionalString(account.Data, "status") != DocumentStatus(info.Status)
            || OptionalString(account.Data, "stripe_subscription_id") != info.StripeSubscriptionId
            || OptionalDate(account.Data, "current_period_end") != info.CurrentPeriodEnd
            || (OptionalBool(account.Data, "cancel_at_period_end") ?? false) != info.CancelAtPeriodEnd
            || (info.StripeCustomerId is { } customerId && OptionalString(account.Data, "stripe_customer_id") != customerId);
    }

    private static JsonElement ProjectionFields(AccountView view, EventRow? newest)
    {
        var info = view.Billing.Subscription;
        return BuildObject(writer =>
        {
            writer.WriteString("plan_id", view.ShownPlan.Id);
            writer.WriteString("status", DocumentStatus(info.Status));
            WriteOptional(writer, "stripe_subscription_id", info.StripeSubscriptionId);
            WriteOptional(writer, "current_period_end", info.CurrentPeriodEnd);
            writer.WriteBoolean("cancel_at_period_end", info.CancelAtPeriodEnd);
            if (info.StripeCustomerId is { } customerId)
            {
                writer.WriteString("stripe_customer_id", customerId);
            }

            if (newest is { } row)
            {
                writer.WriteNumber(LastEventCreatedField, row.Created);
                writer.WriteString(LastEventIdField, row.EventId);
                writer.WriteString(LastEventTypeField, row.EventType);
            }
        });
    }

    [LoggerMessage(EventId = 7626, Level = LogLevel.Warning, Message = "The account document of {UserId} was not brought up to its derived billing state after {Trigger}: {Reason}. Billing reads derive from the stored events; only a rolled-back build reads the account document, and the next derivation retries")]
    private static partial void LogProjectionSkipped(ILogger logger, string userId, string trigger, string reason);

    [LoggerMessage(EventId = 7627, Level = LogLevel.Warning, Message = "Billing for {UserId} read only the newest {Limit} stored Stripe events that still wait for extraction; older ones count once the extraction sweep reaches them")]
    private static partial void LogUnextractedLimit(ILogger logger, string userId, int limit);

    [LoggerMessage(EventId = 7628, Level = LogLevel.Warning, Message = "Billing for {UserId} found {Count} subscriptions on other Stripe customers and reads the rows of the first {Limit} only")]
    private static partial void LogForeignLimit(ILogger logger, string userId, int count, int limit);
}
