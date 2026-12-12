using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private async ValueTask<AccountSourcesOutcome> BridgedAsync(string userId, AccountSources sources, CancellationToken cancellationToken)
    {
        if (BridgeRow(userId, sources) is not { } bridge)
        {
            return sources;
        }

        var inserted = await engine.InsertDocumentAsync(Db, BillingEventsCol, EventDocument(bridge, RowPayload("account_document", bridge)), bridge.EventId, cancellationToken);
        var failure = inserted switch
        {
            StoredDocument => null,
            UniqueConstraintFailure => null,
            ForeignKeyFailure fk => fk.Detail,
            CollectionNotFound nf => Failed(nf).Message,
            DocumentNotFound dnf => Failed(dnf).Message,
            EngineValidationFailure v => v.Message,
            StorageFailure s => s.Detail,
        };
        if (failure is { } reason)
        {
            LogBridgeNotStored(logger, userId, bridge.SubscriptionId ?? string.Empty, reason);
        }

        return sources with { Rows = [.. sources.Rows, bridge], Cacheable = failure is null };
    }

    private static EventRow? BridgeRow(string userId, AccountSources sources)
    {
        if (sources.Account is not { } account || DocumentState(account) is not { } legacy || IsTerminalStatus(legacy.Status))
        {
            return null;
        }

        var own = sources.Rows.Where(row => row.SubscriptionId == legacy.SubscriptionId).ToArray();
        if (own.Any(static row => row.EventType == BridgedEvent) || (own.Length > 0 && !Belongs(own, userId, AccountCustomer(account), sources)))
        {
            return null;
        }

        var plans = PlansById(sources.Plans);
        var legacyPlan = OptionalString(account.Data, "plan_id") is { } id && plans.GetValueOrDefault(id) is { Slug: not FreePlanSlug } plan
            ? plan
            : null;
        var needsStatus = !own.Any(static row => IsStatusRow(row.EventType));
        var needsPlan = legacyPlan is not null && !own.Any(row => row.PlanId is { } planId && plans.ContainsKey(planId));
        return needsStatus || needsPlan
            ? new EventRow(
                $"tsbridge_{RowHash(userId, legacy.SubscriptionId)}",
                BridgedEvent,
                0,
                legacy.SubscriptionId,
                legacy.CustomerId,
                userId,
                legacy.Status,
                legacy.PeriodEnd,
                legacyPlan?.Id,
                legacy.CancelAtPeriodEnd,
                null,
                false)
            : null;
    }

    private static string RowHash(params ReadOnlySpan<string?> parts)
    {
        var material = new StringBuilder();
        foreach (var part in parts)
        {
            material.Append(part ?? string.Empty).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString())))[..32];
    }

    private static JsonElement RowPayload(string source, EventRow row) =>
        BuildObject(writer =>
        {
            writer.WriteString("source", source);
            WriteOptional(writer, RowSubscriptionField, row.SubscriptionId);
            WriteOptional(writer, RowCustomerField, row.CustomerId);
            WriteOptional(writer, RowStatusField, row.Status);
            WriteOptional(writer, RowPlanField, row.PlanId);
            WriteOptional(writer, RowPeriodEndField, row.PeriodEnd);
            WriteOptional(writer, RowCancelField, row.CancelAtPeriodEnd);
            if (row.Created > 0)
            {
                writer.WriteString("answered_at", DateTimeOffset.FromUnixTimeSeconds(row.Created).ToString("O", CultureInfo.InvariantCulture));
            }
        });

    [LoggerMessage(EventId = 7633, Level = LogLevel.Warning, Message = "The pre-upgrade billing state of {UserId} for subscription {SubscriptionId} was read from the account document but could not be stored as a bridge row: {Reason}. This derivation uses it anyway and the next one stores it")]
    private static partial void LogBridgeNotStored(ILogger logger, string userId, string subscriptionId, string reason);
}
