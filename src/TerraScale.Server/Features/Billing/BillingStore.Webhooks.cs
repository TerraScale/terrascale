using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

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

    private readonly record struct SubscriptionWrite(string DocId, JsonElement Fields, StoredDocument Previous, string? Replaces = null);

    private readonly record struct NoTransition(string Reason);

    private readonly record struct RetryTransition(string Reason);

    private readonly union TransitionPlan(SubscriptionWrite, NoTransition, RetryTransition, BillingStorageError);

    private readonly union EventSeenOutcome(bool, BillingStorageError);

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
        if (!IsTransitionEvent(stripeEvent.Type))
        {
            return await CommitAsync(stripeEvent, new NoTransition("Event type is not handled."), cancellationToken);
        }

        var target = await ResolveEventSubscriptionAsync(stripeEvent, cancellationToken);
        return target switch
        {
            StoredDocument doc => await PlanUnderGateAsync(doc.Id, stripeEvent, cancellationToken),
            BillingNotFound => await CommitAsync(
                stripeEvent,
                GrantsAccess(stripeEvent)
                    ? new RetryTransition("No TerraScale account matches this paid Stripe event yet.")
                    : new NoTransition("Event matches no subscription."),
                cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> PlanUnderGateAsync(
        string subscriptionDocId,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        await using var lease = await _webhookGates.AcquireAsync(subscriptionDocId, cancellationToken);
        var fresh = await engine.GetDocumentAsync(Db, SubscriptionsCol, subscriptionDocId, cancellationToken: cancellationToken);
        return fresh switch
        {
            StoredDocument doc => await CommitAsync(stripeEvent, await PlanTransitionAsync(doc, stripeEvent, cancellationToken), cancellationToken),
            DocumentNotFound => new WebhookRetryLater(stripeEvent.Id, stripeEvent.Type, "The subscription changed while the event was processed."),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<WebhookProcessOutcome> CommitAsync(
        VerifiedStripeEvent stripeEvent,
        TransitionPlan plan,
        CancellationToken cancellationToken) =>
        plan switch
        {
            SubscriptionWrite { Replaces: { } replaced } write => await CancelReplacedAsync(stripeEvent, write, replaced, cancellationToken),
            SubscriptionWrite write => await ExecuteEventTransactionAsync(stripeEvent, write, cancellationToken),
            NoTransition => await ExecuteEventTransactionAsync(stripeEvent, null, cancellationToken),
            RetryTransition retry => new WebhookRetryLater(stripeEvent.Id, stripeEvent.Type, retry.Reason),
            BillingStorageError s => s,
        };

    private async ValueTask<WebhookProcessOutcome> CancelReplacedAsync(
        VerifiedStripeEvent stripeEvent,
        SubscriptionWrite write,
        string replacedSubscriptionId,
        CancellationToken cancellationToken)
    {
        var cancelled = await stripe.CancelSubscriptionAsync(replacedSubscriptionId, cancellationToken);
        return cancelled switch
        {
            SubscriptionCancelled => await ExecuteEventTransactionAsync(stripeEvent, write, cancellationToken),
            StripeNotConfigured nc => new WebhookRetryLater(
                stripeEvent.Id,
                stripeEvent.Type,
                $"The replaced Stripe subscription '{replacedSubscriptionId}' must be cancelled first: {nc.Message}"),
            StripeApiFailure failure => new WebhookRetryLater(
                stripeEvent.Id,
                stripeEvent.Type,
                $"Cancelling the replaced Stripe subscription '{replacedSubscriptionId}' failed: {failure.Message}"),
        };
    }

    private async ValueTask<WebhookProcessOutcome> ExecuteEventTransactionAsync(
        VerifiedStripeEvent stripeEvent,
        SubscriptionWrite? write,
        CancellationToken cancellationToken)
    {
        var record = BuildObject(writer =>
        {
            writer.WriteString("stripe_event_id", stripeEvent.Id);
            writer.WriteString("event_type", stripeEvent.Type);
            writer.WritePropertyName("payload");
            stripeEvent.Payload.WriteTo(writer);
            writer.WriteString("processed_at", timeProvider.GetUtcNow());
            writer.WriteBoolean(CompactedField, false);
        });
        List<TransactionOperation> operations = [new TransactionOperation(TransactionOpKind.Create, BillingEventsCol, Data: record)];
        if (write is { } update)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Update, SubscriptionsCol, update.DocId, update.Fields));
        }

        var committed = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(operations), cancellationToken);
        return committed switch
        {
            TransactionResponse response => await AppliedAsync(response, stripeEvent, write?.Previous, cancellationToken),
            UniqueConstraintFailure => new WebhookAlreadyProcessed(stripeEvent.Id, stripeEvent.Type),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound => new WebhookRetryLater(stripeEvent.Id, stripeEvent.Type, "The subscription changed while the event was processed."),
            EngineValidationFailure v => Failed(v),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<WebhookProcessOutcome> AppliedAsync(
        TransactionResponse response,
        VerifiedStripeEvent stripeEvent,
        StoredDocument? previous,
        CancellationToken cancellationToken)
    {
        var current = response.Results.FirstOrDefault(static item => item.Collection == SubscriptionsCol)?.Document;
        var transition = previous is { } before && current is { } after
            ? await BuildTransitionAsync(before, after, cancellationToken)
            : null;
        return new WebhookApplied(stripeEvent.Id, stripeEvent.Type, transition);
    }

    private async ValueTask<BillingTransition> BuildTransitionAsync(
        StoredDocument previous,
        StoredDocument current,
        CancellationToken cancellationToken)
    {
        var (previousSlug, previousName) = await PlanLabelAsync(RequiredString(previous.Data, "plan_id"), cancellationToken);
        var (newSlug, newName) = await PlanLabelAsync(RequiredString(current.Data, "plan_id"), cancellationToken);
        return new BillingTransition(
            RequiredString(current.Data, "user_id"),
            previousSlug,
            previousName,
            newSlug,
            newName,
            RequiredString(previous.Data, "status"),
            RequiredString(current.Data, "status"),
            RequiredBool(previous.Data, "cancel_at_period_end"),
            RequiredBool(current.Data, "cancel_at_period_end"),
            OptionalDate(current.Data, "current_period_end"));
    }

    private async ValueTask<(string Slug, string Name)> PlanLabelAsync(string planId, CancellationToken cancellationToken)
    {
        var plan = await engine.GetDocumentAsync(Db, PlansCol, planId, cancellationToken: cancellationToken);
        return plan switch
        {
            StoredDocument planDoc => (RequiredString(planDoc.Data, "slug"), RequiredString(planDoc.Data, "name")),
            DocumentNotFound => (planId, planId),
            CollectionNotFound => (planId, planId),
            EngineValidationFailure => (planId, planId),
            StorageFailure => (planId, planId),
        };
    }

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

    private static bool GrantsAccess(VerifiedStripeEvent stripeEvent) =>
        (stripeEvent.Type is CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent
            && string.Equals(stripeEvent.PaymentStatus, PaidPaymentStatus, StringComparison.Ordinal))
        || (stripeEvent.Type is SubscriptionCreatedEvent or SubscriptionUpdatedEvent
            && GrantsPaidPlan(MapStripeStatus(stripeEvent.Status)));

    private async ValueTask<PlanLookupOutcome> ResolveEventPlanAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.PriceId is { Length: > 0 } priceId)
        {
            return await FindPlanAsync("stripe_price_id", priceId, cancellationToken);
        }

        return await FindPlanBySlugAsync(stripeEvent.PlanSlug, cancellationToken);
    }

    private async ValueTask<SubscriptionDocOutcome> ResolveEventSubscriptionAsync(
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.UserId is not { Length: > 0 } userId)
        {
            return await ResolveByStripeIdsAsync(stripeEvent, cancellationToken);
        }
        var byUser = await EnsureSubscriptionDocAsync(userId, cancellationToken);
        return byUser switch
        {
            StoredDocument doc => doc,
            BillingNotFound => await ResolveByStripeIdsAsync(stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<SubscriptionDocOutcome> ResolveByStripeIdsAsync(
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        if (stripeEvent.SubscriptionId is not { Length: > 0 } subscriptionId)
        {
            return await ResolveByCustomerAsync(stripeEvent.CustomerId, cancellationToken);
        }
        var bySubscription = await FindSubscriptionDocAsync("stripe_subscription_id", subscriptionId, cancellationToken);
        return bySubscription switch
        {
            StoredDocument doc => doc,
            BillingNotFound => await ResolveByCustomerAsync(stripeEvent.CustomerId, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<SubscriptionDocOutcome> ResolveByCustomerAsync(string? customerId, CancellationToken cancellationToken)
    {
        if (customerId is not { Length: > 0 } value)
        {
            return new BillingNotFound("Event matches no subscription.");
        }
        return await FindSubscriptionDocAsync("stripe_customer_id", value, cancellationToken);
    }

    private async ValueTask<TransitionPlan> PlanTransitionAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var lastCreated = OptionalLong(doc.Data, LastEventCreatedField);
        if (stripeEvent.Created is { } created && lastCreated is { } last && !FollowsLastEvent(doc, stripeEvent, created.ToUnixTimeSeconds(), last))
        {
            return new NoTransition("Event is older than, a duplicate of, or superseded by the last applied Stripe event.");
        }

        var currentStatus = RequiredString(doc.Data, "status");
        var currentSubscriptionId = OptionalString(doc.Data, "stripe_subscription_id");
        var isCheckout = stripeEvent.Type is CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent;
        if (isCheckout && string.Equals(stripeEvent.PaymentStatus, NoPaymentRequiredStatus, StringComparison.Ordinal))
        {
            return stripeEvent.CustomerId is { } linkedCustomer
                ? Write(doc, stripeEvent, writer => writer.WriteString("stripe_customer_id", linkedCustomer))
                : new NoTransition("Checkout completed without payment; awaiting the subscription event.");
        }

        if (isCheckout && !string.Equals(stripeEvent.PaymentStatus, PaidPaymentStatus, StringComparison.Ordinal))
        {
            return new NoTransition("Checkout is not paid.");
        }

        if (stripeEvent.Type is InvoicePaidEvent or InvoicePaymentSucceededEvent)
        {
            return currentStatus == PastDueStatus && currentSubscriptionId is not null && !IsForeignSubscription(currentSubscriptionId, stripeEvent)
                ? Write(doc, stripeEvent, writer => writer.WriteString("status", ActiveStatus))
                : new NoTransition("Invoice payment does not change the subscription.");
        }

        var status = isCheckout ? ActiveStatus : MapStripeStatus(stripeEvent.Status);
        var paymentFailed = stripeEvent.Type == PaymentFailedEvent;
        var downgrade = stripeEvent.Type == SubscriptionDeletedEvent || (!paymentFailed && status == CanceledStatus);
        if ((downgrade || paymentFailed) && IsForeignSubscription(currentSubscriptionId, stripeEvent))
        {
            return new NoTransition("Event targets a replaced Stripe subscription.");
        }

        if (paymentFailed && currentSubscriptionId is null)
        {
            return new NoTransition("Payment failure targets no Stripe subscription held by this account.");
        }

        if (paymentFailed)
        {
            return Write(doc, stripeEvent, writer => writer.WriteString("status", PastDueStatus));
        }

        if (downgrade)
        {
            return await DowngradeToFreeAsync(doc, stripeEvent, cancellationToken);
        }

        if (!GrantsPaidPlan(status))
        {
            return RecordUnpaidStatus(doc, stripeEvent, status, currentStatus, currentSubscriptionId);
        }

        var plan = await ResolveEventPlanAsync(stripeEvent, cancellationToken);
        return plan switch
        {
            PlanInfo resolved => Activate(doc, stripeEvent, status, resolved.Id) with
            {
                Replaces = HoldsLiveSubscription(currentStatus, currentSubscriptionId) && IsForeignSubscription(currentSubscriptionId, stripeEvent)
                    ? currentSubscriptionId
                    : null,
            },
            BillingNotFound => new RetryTransition("The paid Stripe price or plan is not recognized."),
            BillingStorageError s => s,
        };
    }

    private static TransitionPlan RecordUnpaidStatus(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        string status,
        string currentStatus,
        string? currentSubscriptionId)
    {
        if (GrantsPaidPlan(currentStatus) && IsForeignSubscription(currentSubscriptionId, stripeEvent))
        {
            return new NoTransition("Event targets a replaced Stripe subscription.");
        }

        if (status == IncompleteStatus)
        {
            return stripeEvent.CustomerId is { } customerId
                ? Write(doc, stripeEvent, writer => writer.WriteString("stripe_customer_id", customerId))
                : new NoTransition("Incomplete subscription carries no customer.");
        }

        return Activate(doc, stripeEvent, status, null);
    }

    private async ValueTask<TransitionPlan> DowngradeToFreeAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var free = await GetPlanBySlugAsync(FreePlanSlug, cancellationToken);
        return free switch
        {
            PlanInfo plan => Write(doc, stripeEvent, writer =>
            {
                writer.WriteString("plan_id", plan.Id);
                writer.WriteString("status", ActiveStatus);
                writer.WriteNull("stripe_subscription_id");
                writer.WriteNull("current_period_end");
                writer.WriteBoolean("cancel_at_period_end", false);
                if (stripeEvent.CustomerId is { } customerId)
                {
                    writer.WriteString("stripe_customer_id", customerId);
                }
            }),
            BillingNotFound => new BillingStorageError("Default free plan is missing."),
            BillingStorageError s => s,
        };
    }

    private static SubscriptionWrite Activate(StoredDocument doc, VerifiedStripeEvent stripeEvent, string status, string? planId) =>
        Write(doc, stripeEvent, writer =>
        {
            writer.WriteString("status", status);
            if (planId is { } resolvedPlanId)
            {
                writer.WriteString("plan_id", resolvedPlanId);
            }
            if (stripeEvent.CustomerId is { } customerId)
            {
                writer.WriteString("stripe_customer_id", customerId);
            }
            if (stripeEvent.SubscriptionId is { } subscriptionId)
            {
                writer.WriteString("stripe_subscription_id", subscriptionId);
            }
            if (stripeEvent.CurrentPeriodEnd is { } periodEnd)
            {
                writer.WriteString("current_period_end", periodEnd);
            }
            if (stripeEvent.CancelAtPeriodEnd is { } cancelAtPeriodEnd)
            {
                writer.WriteBoolean("cancel_at_period_end", cancelAtPeriodEnd);
            }
        });

    private static bool FollowsLastEvent(StoredDocument doc, VerifiedStripeEvent stripeEvent, long created, long last)
    {
        if (created != last)
        {
            return created > last;
        }

        if (string.Equals(OptionalString(doc.Data, LastEventIdField), stripeEvent.Id, StringComparison.Ordinal))
        {
            return false;
        }

        return !IsTerminalState(doc) || IsTerminalEvent(stripeEvent);
    }

    private static bool IsTerminalState(StoredDocument doc) =>
        RequiredString(doc.Data, "status") == CanceledStatus
        || OptionalString(doc.Data, LastEventTypeField) == SubscriptionDeletedEvent;

    private static bool IsTerminalEvent(VerifiedStripeEvent stripeEvent) =>
        stripeEvent.Type == SubscriptionDeletedEvent
        || (stripeEvent.Type != PaymentFailedEvent && MapStripeStatus(stripeEvent.Status) == CanceledStatus);

    private static SubscriptionWrite Write(StoredDocument doc, VerifiedStripeEvent stripeEvent, Action<Utf8JsonWriter> writeFields)
    {
        var lastCreated = OptionalLong(doc.Data, LastEventCreatedField);
        return new SubscriptionWrite(
            doc.Id,
            BuildObject(writer =>
            {
                writeFields(writer);
                writer.WriteString(LastEventIdField, stripeEvent.Id);
                writer.WriteString(LastEventTypeField, stripeEvent.Type);
                if (stripeEvent.Created is { } created)
                {
                    writer.WriteNumber(LastEventCreatedField, Math.Max(created.ToUnixTimeSeconds(), lastCreated ?? 0));
                }
            }),
            doc);
    }

    private static bool HoldsLiveSubscription(string status, string? subscriptionId) =>
        subscriptionId is { Length: > 0 } && status is ActiveStatus or TrialingStatus or PastDueStatus;

    private static bool IsForeignSubscription(string? currentSubscriptionId, VerifiedStripeEvent stripeEvent) =>
        stripeEvent.SubscriptionId is { } eventSubscriptionId
        && currentSubscriptionId is { } storedSubscriptionId
        && !string.Equals(eventSubscriptionId, storedSubscriptionId, StringComparison.Ordinal);

    private static string MapStripeStatus(string? stripeStatus) =>
        stripeStatus is { } value && StripeStatusMap.TryGetValue(value, out var mapped) ? mapped : IncompleteStatus;
}
