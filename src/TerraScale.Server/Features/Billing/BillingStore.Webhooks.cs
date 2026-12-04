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

    private readonly union TransitionOutcome(WebhookApplied, BillingStorageError);

    public async ValueTask<WebhookProcessOutcome> ProcessWebhookEventAsync(
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var processedAt = timeProvider.GetUtcNow();
        var payload = BuildObject(writer =>
        {
            writer.WriteString("stripe_event_id", stripeEvent.Id);
            writer.WriteString("event_type", stripeEvent.Type);
            writer.WritePropertyName("payload");
            stripeEvent.Payload.WriteTo(writer);
            writer.WriteString("processed_at", processedAt);
        });
        var recorded = await engine.InsertDocumentAsync(Db, BillingEventsCol, payload, cancellationToken: cancellationToken);
        return recorded switch
        {
            StoredDocument record => await ApplyRecordedEventAsync(record.Id, stripeEvent, cancellationToken),
            UniqueConstraintFailure => new WebhookAlreadyProcessed(stripeEvent.Id, stripeEvent.Type),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<PlanLookupOutcome> ResolveEventPlanAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.PriceId is not { Length: > 0 } priceId)
        {
            return await FindPlanBySlugAsync(stripeEvent.PlanSlug, cancellationToken);
        }
        var byPrice = await FindPlanAsync("stripe_price_id", priceId, cancellationToken);
        return byPrice switch
        {
            PlanInfo plan => plan,
            BillingNotFound => await FindPlanBySlugAsync(stripeEvent.PlanSlug, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> ApplyRecordedEventAsync(
        string recordId,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var applied = await ApplyTransitionAsync(stripeEvent, cancellationToken);
        return applied switch
        {
            WebhookApplied ok => ok,
            BillingStorageError failure => await ReleaseEventAsync(recordId, failure, cancellationToken),
        };
    }

    private async ValueTask<WebhookProcessOutcome> ReleaseEventAsync(
        string recordId,
        BillingStorageError failure,
        CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(Db, BillingEventsCol, recordId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => failure,
            DocumentNotFound => failure,
            CollectionNotFound nf => new BillingStorageError($"{failure.Message} Event release failed: {Failed(nf).Message}"),
            ForeignKeyFailure fk => new BillingStorageError($"{failure.Message} Event release failed: {fk.Detail}"),
            StorageFailure s => new BillingStorageError($"{failure.Message} Event release failed: {s.Detail}"),
        };
    }

    private async ValueTask<TransitionOutcome> ApplyTransitionAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.Type is not (CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent or SubscriptionCreatedEvent
            or SubscriptionUpdatedEvent or SubscriptionDeletedEvent or PaymentFailedEvent))
        {
            return new WebhookApplied(stripeEvent.Id, stripeEvent.Type);
        }
        var target = await ResolveEventSubscriptionAsync(stripeEvent, cancellationToken);
        return target switch
        {
            StoredDocument doc => await ApplyToSubscriptionAsync(doc, stripeEvent, cancellationToken),
            BillingNotFound => new WebhookApplied(stripeEvent.Id, stripeEvent.Type),
            BillingStorageError s => s,
        };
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

    private async ValueTask<TransitionOutcome> ApplyToSubscriptionAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var isCheckout = stripeEvent.Type is CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent;
        if (isCheckout && !string.Equals(stripeEvent.PaymentStatus, PaidPaymentStatus, StringComparison.Ordinal))
        {
            return new WebhookApplied(stripeEvent.Id, stripeEvent.Type);
        }
        var status = isCheckout ? ActiveStatus : MapStripeStatus(stripeEvent.Status);
        var paymentFailed = stripeEvent.Type == PaymentFailedEvent;
        var downgrade = stripeEvent.Type == SubscriptionDeletedEvent || (!paymentFailed && status == CanceledStatus);
        if ((downgrade || paymentFailed) && IsForeignSubscription(OptionalString(doc.Data, "stripe_subscription_id"), stripeEvent))
        {
            return new WebhookApplied(stripeEvent.Id, stripeEvent.Type);
        }
        if (paymentFailed)
        {
            return await WriteSubscriptionAsync(doc.Id, stripeEvent, writer => writer.WriteString("status", PastDueStatus), cancellationToken);
        }
        if (downgrade)
        {
            return await DowngradeToFreeAsync(doc.Id, stripeEvent, cancellationToken);
        }
        if (!GrantsPaidPlan(status))
        {
            return await RecordUnpaidStatusAsync(doc, stripeEvent, status, cancellationToken);
        }
        var plan =await ResolveEventPlanAsync(stripeEvent, cancellationToken);
        return plan switch
        {
            PlanInfo resolved => await ActivateAsync(doc.Id, stripeEvent, status, resolved.Id, cancellationToken),
            BillingNotFound => await ActivateAsync(doc.Id, stripeEvent, status, null, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<TransitionOutcome> RecordUnpaidStatusAsync(
        StoredDocument doc,
        VerifiedStripeEvent stripeEvent,
        string status,
        CancellationToken cancellationToken)
    {
        var currentStatus = RequiredString(doc.Data, "status");
        var currentSubscriptionId = OptionalString(doc.Data, "stripe_subscription_id");
        if (GrantsPaidPlan(currentStatus) && IsForeignSubscription(currentSubscriptionId, stripeEvent))
        {
            return new WebhookApplied(stripeEvent.Id, stripeEvent.Type);
        }
        if (status == IncompleteStatus)
        {
            return stripeEvent.CustomerId is { } customerId
                ? await WriteSubscriptionAsync(doc.Id, stripeEvent, writer => writer.WriteString("stripe_customer_id", customerId), cancellationToken)
                : new WebhookApplied(stripeEvent.Id, stripeEvent.Type);
        }
        return await ActivateAsync(doc.Id, stripeEvent, status, null, cancellationToken);
    }

    private async ValueTask<TransitionOutcome> DowngradeToFreeAsync(
        string subscriptionDocId,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var free = await GetPlanBySlugAsync(FreePlanSlug, cancellationToken);
        return free switch
        {
            PlanInfo plan => await WriteSubscriptionAsync(
                subscriptionDocId,
                stripeEvent,
                writer =>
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
                },
                cancellationToken),
            BillingNotFound => new BillingStorageError("Default free plan is missing."),
            BillingStorageError s => s,
        };
    }

    private ValueTask<TransitionOutcome> ActivateAsync(
        string subscriptionDocId,
        VerifiedStripeEvent stripeEvent,
        string status,
        string? planId,
        CancellationToken cancellationToken) =>
        WriteSubscriptionAsync(
            subscriptionDocId,
            stripeEvent,
            writer =>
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
            },
            cancellationToken);

    private async ValueTask<TransitionOutcome> WriteSubscriptionAsync(
        string subscriptionDocId,
        VerifiedStripeEvent stripeEvent,
        Action<Utf8JsonWriter> writeFields,
        CancellationToken cancellationToken)
    {
        var payload = BuildObject(writeFields);
        var updated = await engine.UpdateDocumentAsync(Db, SubscriptionsCol, subscriptionDocId, payload, partial: true, cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument doc => await PublishBillingUpdatedAsync(doc, stripeEvent, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            UniqueConstraintFailure u => Failed(u),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<TransitionOutcome> PublishBillingUpdatedAsync(
        StoredDocument subscription,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var planId = RequiredString(subscription.Data, "plan_id");
        var plan = await engine.GetDocumentAsync(Db, PlansCol, planId, cancellationToken: cancellationToken);
        var planSlug = plan switch
        {
            StoredDocument planDoc => RequiredString(planDoc.Data, "slug"),
            DocumentNotFound => planId,
            CollectionNotFound => planId,
            EngineValidationFailure => planId,
            StorageFailure => planId,
        };
        events.Publish(new BillingUpdatedEvent(
            RequiredString(subscription.Data, "user_id"),
            planSlug,
            RequiredString(subscription.Data, "status"),
            timeProvider.GetUtcNow()));
        return new WebhookApplied(stripeEvent.Id, stripeEvent.Type);
    }

    private static bool IsForeignSubscription(string? currentSubscriptionId, VerifiedStripeEvent stripeEvent) =>
        stripeEvent.SubscriptionId is { } eventSubscriptionId
        && currentSubscriptionId is { } storedSubscriptionId
        && !string.Equals(eventSubscriptionId, storedSubscriptionId, StringComparison.Ordinal);

    private static string MapStripeStatus(string? stripeStatus) =>
        stripeStatus is { } value && StripeStatusMap.TryGetValue(value, out var mapped) ? mapped : IncompleteStatus;
}
