using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private static readonly FrozenDictionary<string, string> StripeStatusMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["active"] = ActiveStatus,
        ["trialing"] = TrialingStatus,
        ["past_due"] = PastDueStatus,
        ["unpaid"] = PastDueStatus,
        ["paused"] = PastDueStatus,
        ["canceled"] = CanceledStatus,
        ["incomplete"] = IncompleteStatus,
        ["incomplete_expired"] = CanceledStatus,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly union EventSeenOutcome(bool, BillingStorageError);

    private readonly record struct EventUser(string? UserId);

    private readonly union EventUserOutcome(EventUser, BillingStorageError);

    private readonly record struct AccountRefresh(BillingTransition? Transition, IReadOnlyList<SubscriptionNotice> Notices);

    public async ValueTask<WebhookProcessOutcome> ProcessWebhookEventAsync(
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var seen = await HasBillingEventAsync(stripeEvent.Id, cancellationToken);
        return seen switch
        {
            true => new WebhookAlreadyProcessed(stripeEvent.Id, stripeEvent.Type),
            false => await StoreEventAsync(stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> StoreEventAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        return plans switch
        {
            IReadOnlyList<PlanInfo> known => await StoreLinkedEventAsync(stripeEvent, known, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> StoreLinkedEventAsync(
        VerifiedStripeEvent stripeEvent,
        IReadOnlyList<PlanInfo> plans,
        CancellationToken cancellationToken)
    {
        var user = await EventUserAsync(stripeEvent, cancellationToken);
        return user switch
        {
            EventUser linked => await InsertEventAsync(stripeEvent, Extract(stripeEvent, linked.UserId, plans), cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<EventUserOutcome> EventUserAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.UserId is { Length: > 0 } known)
        {
            return new EventUser(known);
        }

        if (!AffectsSubscription(stripeEvent.Type)
            || stripeEvent.SubscriptionId is not { Length: > 0 }
            || stripeEvent.CustomerId is not { Length: > 0 } customer)
        {
            return new EventUser(null);
        }

        var account = await FindSubscriptionDocAsync("stripe_customer_id", customer, cancellationToken);
        return account switch
        {
            StoredDocument doc => new EventUser(OptionalString(doc.Data, "user_id")),
            BillingNotFound => new EventUser(null),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> InsertEventAsync(
        VerifiedStripeEvent stripeEvent,
        ExtractedEvent extracted,
        CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(
            Db,
            BillingEventsCol,
            EventDocument(extracted.Row, stripeEvent.Payload),
            EventDocId(stripeEvent.Id),
            cancellationToken);
        return inserted switch
        {
            StoredDocument => await AppliedAsync(stripeEvent, extracted, cancellationToken),
            UniqueConstraintFailure => new WebhookAlreadyProcessed(stripeEvent.Id, stripeEvent.Type),
            ForeignKeyFailure fk => Failed(fk),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<WebhookProcessOutcome> AppliedAsync(
        VerifiedStripeEvent stripeEvent,
        ExtractedEvent extracted,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SubscriptionNotice> planNotices = extracted is { UnrecognizedPlan: { } reference, Row.SubscriptionId: { } subscriptionId }
            ? [new UnrecognizedSubscriptionPlan(subscriptionId, reference)]
            : [];
        if (extracted.Row is not { SubscriptionId: not null, UserId: { } userId })
        {
            return new WebhookApplied(stripeEvent.Id, stripeEvent.Type, null, planNotices);
        }

        var refresh = await RefreshAccountAsync(userId, extracted.Row, cancellationToken);
        return new WebhookApplied(stripeEvent.Id, stripeEvent.Type, refresh.Transition, [.. planNotices, .. refresh.Notices]);
    }

    private async ValueTask<AccountRefresh> RefreshAccountAsync(string userId, EventRow row, CancellationToken cancellationToken)
    {
        await using var lease = await _accountGates.AcquireAsync(userId, cancellationToken);
        var account = await EnsureSubscriptionDocAsync(userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await RefreshFromRowsAsync(userId, doc, row, cancellationToken),
            BillingNotFound nf => Skipped(userId, row, nf.Message),
            BillingStorageError s => Skipped(userId, row, s.Message),
        };
    }

    private async ValueTask<AccountRefresh> RefreshFromRowsAsync(string userId, StoredDocument account, EventRow row, CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        return sources switch
        {
            AccountSources found => await ProjectAsync(userId, account, found, row, cancellationToken),
            BillingStorageError s => Skipped(userId, row, s.Message),
        };
    }

    private async ValueTask<AccountRefresh> ProjectAsync(
        string userId,
        StoredDocument account,
        AccountSources sources,
        EventRow row,
        CancellationToken cancellationToken)
    {
        var before = Derive(userId, sources, row.EventId);
        var after = Derive(userId, sources, null);
        return (View(userId, sources, before), View(userId, sources, after)) switch
        {
            (AccountView previous, AccountView next) => await WriteProjectionAsync(userId, account, row, previous, next, DuplicateNotices(userId, before, after), cancellationToken),
            (BillingStorageError s, AccountView) => Skipped(userId, row, s.Message),
            (AccountView, BillingStorageError s) => Skipped(userId, row, s.Message),
            (BillingStorageError s, BillingStorageError) => Skipped(userId, row, s.Message),
        };
    }

    private async ValueTask<AccountRefresh> WriteProjectionAsync(
        string userId,
        StoredDocument account,
        EventRow row,
        AccountView previous,
        AccountView next,
        IReadOnlyList<SubscriptionNotice> notices,
        CancellationToken cancellationToken)
    {
        var transition = Transition(previous.Billing.Subscription, next.Billing.Subscription);
        var updated = await engine.UpdateDocumentAsync(
            Db,
            SubscriptionsCol,
            account.Id,
            ProjectionFields(account, next, row),
            partial: true,
            cancellationToken: cancellationToken);
        var failure = updated switch
        {
            StoredDocument => null,
            CollectionNotFound nf => Failed(nf).Message,
            DocumentNotFound dnf => Failed(dnf).Message,
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        return failure is { } reason
            ? new AccountRefresh(transition, [.. notices, new AccountProjectionSkipped(userId, row.EventId, reason)])
            : new AccountRefresh(transition, notices);
    }

    private static AccountRefresh Skipped(string userId, EventRow row, string reason) =>
        new(null, [new AccountProjectionSkipped(userId, row.EventId, reason)]);

    private static IReadOnlyList<SubscriptionNotice> DuplicateNotices(string userId, Derived before, Derived after)
    {
        if (after.Effective is not { } kept)
        {
            return [];
        }

        var keptBefore = before.Granting.Any(state => state.SubscriptionId == kept.SubscriptionId);
        return
        [
            .. after.Granting
                .Where(state => state.SubscriptionId != kept.SubscriptionId
                    && !(keptBefore && before.Granting.Any(prior => prior.SubscriptionId == state.SubscriptionId)))
                .Select(state => (SubscriptionNotice)new DuplicatePaidSubscriptions(userId, kept.SubscriptionId, state.SubscriptionId)),
        ];
    }

    private static JsonElement ProjectionFields(StoredDocument account, AccountView view, EventRow row)
    {
        var info = view.Billing.Subscription;
        var newest = row.Created >= (OptionalLong(account.Data, LastEventCreatedField) ?? 0);
        return BuildObject(writer =>
        {
            writer.WriteString("plan_id", view.ShownPlan.Id);
            writer.WriteString("status", info.Status);
            WriteOptional(writer, "stripe_subscription_id", info.StripeSubscriptionId);
            WriteOptional(writer, "current_period_end", info.CurrentPeriodEnd);
            writer.WriteBoolean("cancel_at_period_end", info.CancelAtPeriodEnd);
            if (info.StripeCustomerId is { } customerId)
            {
                writer.WriteString("stripe_customer_id", customerId);
            }

            if (newest)
            {
                writer.WriteNumber(LastEventCreatedField, row.Created);
                writer.WriteString(LastEventIdField, row.EventId);
                writer.WriteString(LastEventTypeField, row.EventType);
            }
        });
    }

    private static BillingTransition Transition(SubscriptionInfo previous, SubscriptionInfo current) =>
        new(
            current.UserId,
            previous.PlanSlug,
            previous.PlanName,
            current.PlanSlug,
            current.PlanName,
            previous.Status,
            current.Status,
            previous.CancelAtPeriodEnd,
            current.CancelAtPeriodEnd,
            current.CurrentPeriodEnd);

    private async ValueTask<EventSeenOutcome> HasBillingEventAsync(string eventId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            BillingEventsCol,
            new QueryRequest(Where: Eq(EventIdField, eventId), Select: [EventIdField], Limit: 1, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => r.Items.Count > 0,
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static string MapStripeStatus(string? stripeStatus) =>
        stripeStatus is { } value && StripeStatusMap.TryGetValue(value, out var mapped) ? mapped : IncompleteStatus;
}
