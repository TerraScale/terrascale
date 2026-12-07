using System.Text.Json;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private const string ReplacedSubscriptionsField = "replaced_stripe_subscription_ids";

    private async ValueTask<TransitionPlan> PlanTransitionAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var replaced = ReplacedSubscriptions(doc);
        if (stripeEvent.SubscriptionId is { } eventSubscriptionId && replaced.Contains(eventSubscriptionId, StringComparer.Ordinal))
        {
            return new NoTransition("Event targets a Stripe subscription recorded as replaced.");
        }

        var currentStatus = RequiredString(doc.Data, "status");
        var currentSubscriptionId = OptionalString(doc.Data, "stripe_subscription_id");
        if (GrantsAccess(stripeEvent)
            && HoldsLiveSubscription(currentStatus, currentSubscriptionId)
            && currentSubscriptionId is { } held
            && stripeEvent.SubscriptionId is { } incoming
            && !string.Equals(held, incoming, StringComparison.Ordinal))
        {
            return await PlanDuplicateAsync(doc, stripeEvent, held, incoming, replaced, cancellationToken);
        }

        var lastCreated = OptionalLong(doc.Data, LastEventCreatedField);
        if (stripeEvent.Created is { } created && lastCreated is { } last && !FollowsLastEvent(doc, stripeEvent, created.ToUnixTimeSeconds(), last))
        {
            return new NoTransition("Event is older than, a duplicate of, or superseded by the last applied Stripe event.");
        }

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
            return await KeepPaidOrAsync(
                doc,
                stripeEvent,
                replaced,
                endedStillLive: true,
                () => ValueTask.FromResult<TransitionPlan>(Write(doc, stripeEvent, writer => writer.WriteString("status", PastDueStatus))),
                cancellationToken);
        }

        if (downgrade)
        {
            return await KeepPaidOrAsync(doc, stripeEvent, replaced, endedStillLive: false, () => DowngradeToFreeAsync(doc, stripeEvent, cancellationToken), cancellationToken);
        }

        if (!GrantsPaidPlan(status))
        {
            return await RecordUnpaidStatusAsync(doc, stripeEvent, status, currentStatus, currentSubscriptionId, replaced, cancellationToken);
        }

        var plan = await ResolveEventPlanAsync(stripeEvent, cancellationToken);
        return plan switch
        {
            PlanInfo resolved => Activate(doc, stripeEvent, status, resolved.Id),
            BillingNotFound => new RetryTransition("The paid Stripe price or plan is not recognized."),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<TransitionPlan> RecordUnpaidStatusAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        string status,
        string currentStatus,
        string? currentSubscriptionId,
        IReadOnlyList<string> replaced,
        CancellationToken cancellationToken)
    {
        var foreign = IsForeignSubscription(currentSubscriptionId, stripeEvent);
        if (HoldsLiveSubscription(currentStatus, currentSubscriptionId) && foreign)
        {
            return new NoTransition("Event targets a replaced Stripe subscription.");
        }

        if (status == IncompleteStatus)
        {
            return stripeEvent.CustomerId is { } customerId
                ? Write(doc, stripeEvent, writer => writer.WriteString("stripe_customer_id", customerId))
                : new NoTransition("Incomplete subscription carries no customer.");
        }

        var write = Activate(doc, stripeEvent, status, null);
        return foreign || currentSubscriptionId is null
            ? write
            : await KeepPaidOrAsync(doc, stripeEvent, replaced, endedStillLive: true, () => ValueTask.FromResult<TransitionPlan>(write), cancellationToken);
    }

    private async ValueTask<TransitionPlan> PlanDuplicateAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        string held,
        string incoming,
        IReadOnlyList<string> replaced,
        CancellationToken cancellationToken)
    {
        var listed = await ListCustomerSubscriptionsAsync(doc, stripeEvent, cancellationToken);
        return listed switch
        {
            IReadOnlyList<StripeLiveSubscription> live => await PlanAgainstStripeAsync(doc, stripeEvent, held, incoming, replaced, live, cancellationToken),
            StripeNotConfigured => await RecordDuplicateAsync(doc, stripeEvent, held, incoming, replaced, IncomingEventIsNewer(doc, stripeEvent), cancellationToken),
            StripeApiFailure failure => new RetryTransition($"Checking the customer's Stripe subscriptions failed: {failure.Message}"),
        };
    }

    private async ValueTask<TransitionPlan> PlanAgainstStripeAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        string held,
        string incoming,
        IReadOnlyList<string> replaced,
        IReadOnlyList<StripeLiveSubscription> live,
        CancellationToken cancellationToken)
    {
        var incomingLive = live.FirstOrDefault(candidate => candidate.Id == incoming && GrantsPaidPlan(MapStripeStatus(candidate.Status)));
        if (incomingLive is null)
        {
            return new NoTransition("Stripe reports that the other subscription no longer grants a paid plan.");
        }

        var heldLive = live.FirstOrDefault(candidate => candidate.Id == held && HoldsLiveSubscription(MapStripeStatus(candidate.Status), candidate.Id));
        if (heldLive is null)
        {
            return await ActivateIncomingAsync(doc, stripeEvent, replaced, null, cancellationToken);
        }

        var order = Nullable.Compare(incomingLive.Created, heldLive.Created);
        var incomingFirst = order < 0 || (order == 0 && string.CompareOrdinal(incoming, held) < 0);
        return await RecordDuplicateAsync(doc, stripeEvent, held, incoming, replaced, incomingFirst, cancellationToken);
    }

    private static bool IncomingEventIsNewer(StoredDocument doc, VerifiedStripeEvent stripeEvent) =>
        stripeEvent.Created is { } created
        && (OptionalLong(doc.Data, LastEventCreatedField) is not { } last || created.ToUnixTimeSeconds() > last);

    private async ValueTask<TransitionPlan> RecordDuplicateAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        string held,
        string incoming,
        IReadOnlyList<string> replaced,
        bool incomingBecomesCurrent,
        CancellationToken cancellationToken)
    {
        var userId = RequiredString(doc.Data, "user_id");
        if (!incomingBecomesCurrent)
        {
            return new SubscriptionWrite(
                doc.Id,
                BuildObject(writer => WriteReplaced(writer, Including(replaced, incoming))),
                doc,
                new DuplicateSubscriptionRecorded(userId, held, incoming));
        }

        return await ActivateIncomingAsync(doc, stripeEvent, Including(replaced, held), new DuplicateSubscriptionRecorded(userId, incoming, held), cancellationToken);
    }

    private async ValueTask<TransitionPlan> ActivateIncomingAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        IReadOnlyList<string> replaced,
        SubscriptionNotice? notice,
        CancellationToken cancellationToken)
    {
        var status = stripeEvent.Type is CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent ? ActiveStatus : MapStripeStatus(stripeEvent.Status);
        var plan = await ResolveEventPlanAsync(stripeEvent, cancellationToken);
        return plan switch
        {
            PlanInfo resolved => Activate(doc, stripeEvent, status, resolved.Id, replaced) with { Notice = notice },
            BillingNotFound => new RetryTransition("The paid Stripe price or plan is not recognized."),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<TransitionPlan> KeepPaidOrAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        IReadOnlyList<string> replaced,
        bool endedStillLive,
        Func<ValueTask<TransitionPlan>> fallback,
        CancellationToken cancellationToken)
    {
        var ended = OptionalString(doc.Data, "stripe_subscription_id") ?? stripeEvent.SubscriptionId;
        var listed = await ListCustomerSubscriptionsAsync(doc, stripeEvent, cancellationToken);
        return listed switch
        {
            IReadOnlyList<StripeLiveSubscription> live when PaidAlternative(live, replaced, ended, stripeEvent.SubscriptionId) is { } other =>
                await AdoptAsync(doc, stripeEvent, other, replaced, endedStillLive ? ended : null, ended, cancellationToken),
            IReadOnlyList<StripeLiveSubscription> => await fallback(),
            StripeNotConfigured => await fallback(),
            StripeApiFailure failure => new RetryTransition($"Checking the customer's Stripe subscriptions failed: {failure.Message}"),
        };
    }

    private async ValueTask<LiveSubscriptionsOutcome> ListCustomerSubscriptionsAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken) =>
        (stripeEvent.CustomerId ?? OptionalString(doc.Data, "stripe_customer_id")) is { } customerId
            ? await stripe.ListLiveSubscriptionsAsync(customerId, cancellationToken)
            : new StripeNotConfigured("No Stripe customer is linked to this account.");

    private static StripeLiveSubscription? PaidAlternative(
        IReadOnlyList<StripeLiveSubscription> live,
        IReadOnlyList<string> replaced,
        string? ended,
        string? eventSubscriptionId) =>
        live
            .Where(candidate => candidate.Id != ended && candidate.Id != eventSubscriptionId && GrantsPaidPlan(MapStripeStatus(candidate.Status)))
            .OrderBy(candidate => replaced.Contains(candidate.Id, StringComparer.Ordinal))
            .FirstOrDefault();

    private async ValueTask<TransitionPlan> AdoptAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        StripeLiveSubscription other,
        IReadOnlyList<string> replaced,
        string? stillLive,
        string? ended,
        CancellationToken cancellationToken)
    {
        var plan = other.PriceId is { } priceId
            ? await FindPlanAsync("stripe_price_id", priceId, cancellationToken)
            : await FindPlanBySlugAsync(other.PlanSlug, cancellationToken);
        var userId = RequiredString(doc.Data, "user_id");
        var keep = replaced.Where(id => id != other.Id).ToList();
        SubscriptionNotice notice = stillLive is { } loser
            ? new DuplicateSubscriptionRecorded(userId, other.Id, loser)
            : new PaidSubscriptionAdopted(userId, ended, other.Id);
        if (stillLive is { } recorded && !keep.Contains(recorded, StringComparer.Ordinal))
        {
            keep.Add(recorded);
        }

        return plan switch
        {
            PlanInfo resolved => Write(doc, stripeEvent, writer =>
            {
                writer.WriteString("status", MapStripeStatus(other.Status));
                writer.WriteString("plan_id", resolved.Id);
                writer.WriteString("stripe_subscription_id", other.Id);
                if (other.CurrentPeriodEnd is { } periodEnd)
                {
                    writer.WriteString("current_period_end", periodEnd);
                }
                else
                {
                    writer.WriteNull("current_period_end");
                }

                writer.WriteBoolean("cancel_at_period_end", other.CancelAtPeriodEnd);
                WriteReplaced(writer, keep);
            }) with
            {
                Notice = notice,
            },
            BillingNotFound => new RetryTransition("The plan of the remaining paid Stripe subscription is not recognized."),
            BillingStorageError s => s,
        };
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

    private static SubscriptionWrite Activate(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        string status,
        string? planId,
        IReadOnlyList<string>? replaced = null) =>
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
            if (replaced is { } recorded)
            {
                WriteReplaced(writer, recorded);
            }
        });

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

    private static List<string> ReplacedSubscriptions(StoredDocument doc)
    {
        var ids = new List<string>();
        if (!doc.Data.TryGetValue(ReplacedSubscriptionsField, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return ids;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static List<string> Including(IReadOnlyList<string> replaced, string subscriptionId)
    {
        var ids = replaced.ToList();
        if (!ids.Contains(subscriptionId, StringComparer.Ordinal))
        {
            ids.Add(subscriptionId);
        }

        return ids;
    }

    private static void WriteReplaced(Utf8JsonWriter writer, IReadOnlyList<string> replaced)
    {
        writer.WritePropertyName(ReplacedSubscriptionsField);
        writer.WriteStartArray();
        foreach (var id in replaced)
        {
            writer.WriteStringValue(id);
        }

        writer.WriteEndArray();
    }
}
