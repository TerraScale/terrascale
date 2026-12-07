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

    private readonly record struct NoTransition(string Reason);

    private readonly record struct WebhookWrite(IReadOnlyList<TransactionOperation> Operations, BillingTransition? Transition, IReadOnlyList<SubscriptionNotice> Notices);

    private readonly union EventSeenOutcome(bool, BillingStorageError);

    private readonly union LinkedUserOutcome(string, BillingNotFound, BillingStorageError);

    public async ValueTask<WebhookProcessOutcome> ProcessWebhookEventAsync(
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var seen = await HasBillingEventAsync(stripeEvent.Id, cancellationToken);
        return seen switch
        {
            true => new WebhookAlreadyProcessed(stripeEvent.Id, stripeEvent.Type),
            false => await RouteEventAsync(stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> RouteEventAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (!IsTransitionEvent(stripeEvent.Type) || stripeEvent.SubscriptionId is not { Length: > 0 } subscriptionId)
        {
            return await RecordOnlyAsync(stripeEvent, cancellationToken);
        }

        await using var lease = await _webhookGates.AcquireAsync(subscriptionId, cancellationToken);
        var own = await ReadOwnStateAsync(subscriptionId, cancellationToken);
        return own switch
        {
            SubscriptionState state => await LinkAsync(subscriptionId, state, stripeEvent, cancellationToken),
            BillingNotFound => await LinkAsync(subscriptionId, null, stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> LinkAsync(
        string subscriptionId,
        SubscriptionState? own,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var linked = await LinkedUserAsync(stripeEvent.UserId ?? own?.UserId, stripeEvent.CustomerId ?? own?.CustomerId, cancellationToken);
        return linked switch
        {
            string userId => await ApplyForAccountAsync(subscriptionId, own, userId, stripeEvent, cancellationToken),
            BillingNotFound => await ApplyUnlinkedAsync(subscriptionId, own, stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<LinkedUserOutcome> LinkedUserAsync(string? userId, string? customerId, CancellationToken cancellationToken)
    {
        if (userId is { Length: > 0 } known)
        {
            return known;
        }

        if (customerId is not { Length: > 0 } customer)
        {
            return new BillingNotFound("The event names no TerraScale account and no Stripe customer.");
        }

        var account = await FindSubscriptionDocAsync("stripe_customer_id", customer, cancellationToken);
        return account switch
        {
            StoredDocument doc => RequiredString(doc.Data, "user_id"),
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> ApplyForAccountAsync(
        string subscriptionId,
        SubscriptionState? own,
        string userId,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        await using var lease = await _accountGates.AcquireAsync(userId, cancellationToken);
        var account = await EnsureSubscriptionDocAsync(userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await ApplyLinkedAsync(subscriptionId, own, userId, doc, stripeEvent, cancellationToken),
            BillingNotFound => await ApplyUnlinkedAsync(subscriptionId, own, stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> ApplyUnlinkedAsync(
        string subscriptionId,
        SubscriptionState? own,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var planned = await PlanOwnEventAsync(subscriptionId, own, stripeEvent, cancellationToken);
        return planned switch
        {
            OwnStateWrite write => await CommitAsync(
                stripeEvent,
                new WebhookWrite(
                    [RecordOperation(stripeEvent), UpsertOperation(write.State with { UserId = null })],
                    null,
                    PlanNotices(write)),
                cancellationToken),
            NoTransition => await RecordOnlyAsync(stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> ApplyLinkedAsync(
        string subscriptionId,
        SubscriptionState? own,
        string userId,
        StoredDocument account,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var legacy = LegacyState(account) is { } named && named.SubscriptionId == subscriptionId ? named : null;
        var prior = Merge(legacy, own is { } recorded ? [recorded] : []) is [var merged] ? merged : null;
        var planned = await PlanOwnEventAsync(subscriptionId, prior, stripeEvent, cancellationToken);
        return planned switch
        {
            OwnStateWrite write => await WriteLinkedAsync(userId, account, write, stripeEvent, cancellationToken),
            NoTransition => await RecordOnlyAsync(stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> WriteLinkedAsync(
        string userId,
        StoredDocument account,
        OwnStateWrite write,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        if (sources is not AccountSources found)
        {
            return sources is BillingStorageError sourcesFailure ? sourcesFailure : new BillingStorageError("Reading the account's subscriptions failed.");
        }

        var before = Derive(found);
        var others = found.Subscriptions.Where(state => state.SubscriptionId != write.State.SubscriptionId).ToList();
        var after = Derive(Merge(LegacyState(account), [.. others, write.State with { UserId = userId }]));
        var notices = PlanNotices(write).ToList();
        var own = after.All.First(state => state.SubscriptionId == write.State.SubscriptionId);
        if (DuplicateOf(after, own) is { } kept)
        {
            notices.Add(new DuplicatePaidSubscriptions(userId, kept.SubscriptionId, own.SubscriptionId));
            own = own with { DuplicateLoggedWith = kept.SubscriptionId };
        }
        else if (KeptOver(after, own) is { } duplicate)
        {
            notices.Add(new DuplicatePaidSubscriptions(userId, own.SubscriptionId, duplicate.SubscriptionId));
            own = own with { DuplicateLoggedWith = duplicate.SubscriptionId };
        }

        var beforeView = await ViewAsync(userId, account, before, cancellationToken);
        var afterView = await ViewAsync(userId, account, after, cancellationToken);
        if (beforeView is not AccountView previous || afterView is not AccountView next)
        {
            return beforeView is BillingStorageError beforeFailure ? beforeFailure
                : afterView is BillingStorageError afterFailure ? afterFailure
                : new BillingStorageError("Deriving the account's plan failed.");
        }

        return await CommitAsync(
            stripeEvent,
            new WebhookWrite(
                [
                    RecordOperation(stripeEvent),
                    UpsertOperation(own),
                    new TransactionOperation(TransactionOpKind.Update, SubscriptionsCol, account.Id, ProjectionFields(account, after, next, stripeEvent)),
                ],
                Transition(previous.Billing.Subscription, next.Billing.Subscription),
                notices),
            cancellationToken);
    }

    private static SubscriptionState? DuplicateOf(Derived after, SubscriptionState own) =>
        after.Effective is { } kept
        && kept.SubscriptionId != own.SubscriptionId
        && after.Granting.Any(state => state.SubscriptionId == own.SubscriptionId)
        && !PairLogged(own, kept)
            ? kept
            : null;

    private static SubscriptionState? KeptOver(Derived after, SubscriptionState own) =>
        after.Effective is { } kept && kept.SubscriptionId == own.SubscriptionId
            ? after.Granting.FirstOrDefault(state => state.SubscriptionId != own.SubscriptionId && !PairLogged(own, state))
            : null;

    private static bool PairLogged(SubscriptionState one, SubscriptionState other) =>
        one.DuplicateLoggedWith == other.SubscriptionId || other.DuplicateLoggedWith == one.SubscriptionId;

    private static IReadOnlyList<SubscriptionNotice> PlanNotices(OwnStateWrite write) =>
        write.UnrecognizedPlan is { } reference && GrantsPaidPlan(MapStripeStatus(write.State.Status))
            ? [new UnrecognizedSubscriptionPlan(write.State.SubscriptionId, reference)]
            : [];

    private static JsonElement ProjectionFields(StoredDocument account, Derived after, AccountView view, VerifiedStripeEvent stripeEvent)
    {
        var shown = after.Shown;
        var info = view.Billing.Subscription;
        var lastCreated = shown?.LastEventCreated
            ?? Math.Max(stripeEvent.Created?.ToUnixTimeSeconds() ?? 0, OptionalLong(account.Data, LastEventCreatedField) ?? 0);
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

            writer.WriteNumber(LastEventCreatedField, lastCreated);
            writer.WriteString(LastEventIdField, shown?.LastEventId ?? stripeEvent.Id);
            writer.WriteString(LastEventTypeField, shown?.LastEventType ?? stripeEvent.Type);
        });
    }

    private static TransactionOperation UpsertOperation(SubscriptionState state) =>
        new(
            TransactionOpKind.Upsert,
            StripeSubscriptionsCol,
            StripeSubscriptionDocId(state.SubscriptionId),
            BuildObject(writer =>
            {
                writer.WriteString("stripe_subscription_id", state.SubscriptionId);
                WriteOptional(writer, "user_id", state.UserId);
                WriteOptional(writer, "stripe_customer_id", state.CustomerId);
                WriteOptional(writer, "plan_id", state.Plan?.Id);
                writer.WriteString("status", state.Status);
                WriteOptional(writer, "current_period_end", state.PeriodEnd);
                writer.WriteBoolean("cancel_at_period_end", state.CancelAtPeriodEnd);
                writer.WriteNumber(SubscriptionCreatedField, state.Created);
                writer.WriteNumber(LastEventCreatedField, state.LastEventCreated);
                WriteOptional(writer, LastEventIdField, state.LastEventId);
                WriteOptional(writer, LastEventTypeField, state.LastEventType);
                WriteOptional(writer, DuplicateLoggedField, state.DuplicateLoggedWith);
            }));

    private TransactionOperation RecordOperation(VerifiedStripeEvent stripeEvent) =>
        new(
            TransactionOpKind.Create,
            BillingEventsCol,
            Data: BuildObject(writer =>
            {
                writer.WriteString("stripe_event_id", stripeEvent.Id);
                writer.WriteString("event_type", stripeEvent.Type);
                writer.WritePropertyName("payload");
                stripeEvent.Payload.WriteTo(writer);
                writer.WriteString("processed_at", timeProvider.GetUtcNow());
                writer.WriteBoolean(CompactedField, false);
            }));

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is { } text)
        {
            writer.WriteString(name, text);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is { } date)
        {
            writer.WriteString(name, date);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private ValueTask<WebhookProcessOutcome> RecordOnlyAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken) =>
        CommitAsync(stripeEvent, new WebhookWrite([RecordOperation(stripeEvent)], null, []), cancellationToken);

    private async ValueTask<WebhookProcessOutcome> CommitAsync(
        VerifiedStripeEvent stripeEvent,
        WebhookWrite write,
        CancellationToken cancellationToken)
    {
        var committed = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(write.Operations), cancellationToken);
        return committed switch
        {
            TransactionResponse => new WebhookApplied(stripeEvent.Id, stripeEvent.Type, write.Transition, write.Notices),
            UniqueConstraintFailure => new WebhookAlreadyProcessed(stripeEvent.Id, stripeEvent.Type),
            DocumentNotFound => new WebhookRetryLater(stripeEvent.Id, stripeEvent.Type, "The account changed while the event was processed."),
            ForeignKeyFailure fk => new WebhookRetryLater(stripeEvent.Id, stripeEvent.Type, $"The account or plan is not on this node yet: {fk.Detail}"),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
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
        var res = await engine.QueryAsync(Db, BillingEventsCol, new QueryRequest(Where: Eq("stripe_event_id", eventId), Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r => r.Items.Count > 0,
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static bool IsTransitionEvent(string type) =>
        type is CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent or SubscriptionCreatedEvent
            or SubscriptionUpdatedEvent or SubscriptionDeletedEvent or PaymentFailedEvent
            or InvoicePaidEvent or InvoicePaymentSucceededEvent;

    private static string MapStripeStatus(string? stripeStatus) =>
        stripeStatus is { } value && StripeStatusMap.TryGetValue(value, out var mapped) ? mapped : IncompleteStatus;
}
