using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private readonly record struct OwnStateWrite(SubscriptionState State, string? UnrecognizedPlan);

    private readonly union OwnEventPlan(OwnStateWrite, NoTransition, BillingStorageError);

    private readonly union OwnStateOutcome(SubscriptionState, BillingNotFound, BillingStorageError);

    private async ValueTask<OwnStateOutcome> ReadOwnStateAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            StripeSubscriptionsCol,
            new QueryRequest(
                Where: Eq("id", StripeSubscriptionDocId(subscriptionId)),
                Include: [new IncludeSpec("plan_id", As: PlanIncludeName)],
                Limit: 1,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse { Items: [var doc] } => StateFromDocument(doc, IncludedPlanOrNull(doc)),
            QueryResponse => new BillingNotFound($"Stripe subscription '{subscriptionId}' has no recorded state."),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<OwnEventPlan> PlanOwnEventAsync(
        string subscriptionId,
        SubscriptionState? prior,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var created = stripeEvent.Created?.ToUnixTimeSeconds() ?? 0;
        if (prior is { } seen)
        {
            if (string.Equals(seen.LastEventId, stripeEvent.Id, StringComparison.Ordinal))
            {
                return new NoTransition("The event was already applied to this subscription.");
            }

            if (IsTerminalStatus(seen.Status) && !IsTerminalEvent(stripeEvent))
            {
                return new NoTransition("The subscription already ended; Stripe never reopens an ended subscription.");
            }

            if (created < seen.LastEventCreated)
            {
                return new NoTransition("A newer event for this subscription was already applied.");
            }
        }

        if (stripeEvent.Type is CheckoutCompletedEvent or CheckoutAsyncPaymentSucceededEvent)
        {
            return await PlanCheckoutAsync(subscriptionId, prior, stripeEvent, created, cancellationToken);
        }

        if (stripeEvent.Type is InvoicePaidEvent or InvoicePaymentSucceededEvent)
        {
            return prior is { } paid && MapStripeStatus(paid.Status) == PastDueStatus
                ? Advance(paid, stripeEvent, created, ActiveStatus)
                : new NoTransition("Invoice payment changes only a subscription that is past due; its subscription events carry the rest.");
        }

        if (stripeEvent.Type == PaymentFailedEvent)
        {
            return prior is { } failing && GrantsPaidPlan(MapStripeStatus(failing.Status))
                ? Advance(failing, stripeEvent, created, PastDueStatus)
                : new NoTransition("Payment failure changes only a subscription that grants a paid plan; its subscription events carry the rest.");
        }

        return await PlanSubscriptionEventAsync(subscriptionId, prior, stripeEvent, created, cancellationToken);
    }

    private async ValueTask<OwnEventPlan> PlanCheckoutAsync(
        string subscriptionId,
        SubscriptionState? prior,
        VerifiedStripeEvent stripeEvent,
        long created,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(stripeEvent.PaymentStatus, PaidPaymentStatus, StringComparison.Ordinal))
        {
            return new NoTransition("Checkout is not paid; the subscription events carry its state.");
        }

        if (prior is { Plan: not null } known)
        {
            return Advance(known, stripeEvent, created, ActiveStatus);
        }

        var plan = await FindPlanBySlugAsync(stripeEvent.PlanSlug, cancellationToken);
        return plan switch
        {
            PlanInfo resolved => new OwnStateWrite(NewState(subscriptionId, prior, stripeEvent, created, ActiveStatus, resolved, prior?.PeriodEnd, prior?.CancelAtPeriodEnd ?? false), null),
            BillingNotFound => new OwnStateWrite(NewState(subscriptionId, prior, stripeEvent, created, ActiveStatus, null, prior?.PeriodEnd, prior?.CancelAtPeriodEnd ?? false), stripeEvent.PlanSlug ?? "none"),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<OwnEventPlan> PlanSubscriptionEventAsync(
        string subscriptionId,
        SubscriptionState? prior,
        VerifiedStripeEvent stripeEvent,
        long created,
        CancellationToken cancellationToken)
    {
        var status = stripeEvent.Type == SubscriptionDeletedEvent ? CanceledStatus : stripeEvent.Status ?? IncompleteStatus;
        var periodEnd = stripeEvent.CurrentPeriodEnd ?? prior?.PeriodEnd;
        var cancelAtPeriodEnd = stripeEvent.CancelAtPeriodEnd ?? prior?.CancelAtPeriodEnd ?? false;
        PlanLookupOutcome plan = stripeEvent.PriceId is { Length: > 0 } priceId
            ? await FindPlanAsync("stripe_price_id", priceId, cancellationToken)
            : prior?.Plan is { } priorPlan
                ? priorPlan
                : await FindPlanBySlugAsync(stripeEvent.PlanSlug, cancellationToken);
        return plan switch
        {
            PlanInfo resolved => new OwnStateWrite(NewState(subscriptionId, prior, stripeEvent, created, status, resolved, periodEnd, cancelAtPeriodEnd), null),
            BillingNotFound => new OwnStateWrite(
                NewState(subscriptionId, prior, stripeEvent, created, status, null, periodEnd, cancelAtPeriodEnd),
                stripeEvent.PriceId ?? stripeEvent.PlanSlug ?? "none"),
            BillingStorageError s => s,
        };
    }

    private static OwnStateWrite Advance(SubscriptionState prior, VerifiedStripeEvent stripeEvent, long created, string status) =>
        new(NewState(prior.SubscriptionId, prior, stripeEvent, created, status, prior.Plan, prior.PeriodEnd, prior.CancelAtPeriodEnd), null);

    private static SubscriptionState NewState(
        string subscriptionId,
        SubscriptionState? prior,
        VerifiedStripeEvent stripeEvent,
        long created,
        string status,
        PlanInfo? plan,
        DateTimeOffset? periodEnd,
        bool cancelAtPeriodEnd) =>
        new(
            subscriptionId,
            stripeEvent.UserId ?? prior?.UserId,
            stripeEvent.CustomerId ?? prior?.CustomerId,
            plan,
            status,
            periodEnd,
            cancelAtPeriodEnd,
            stripeEvent.SubscriptionCreated?.ToUnixTimeSeconds() ?? prior?.Created ?? created,
            Math.Max(created, prior?.LastEventCreated ?? 0),
            stripeEvent.Id,
            stripeEvent.Type,
            prior?.DuplicateLoggedWith,
            Legacy: false);

    private static bool IsTerminalEvent(VerifiedStripeEvent stripeEvent) =>
        stripeEvent.Type == SubscriptionDeletedEvent
        || (stripeEvent.Type is SubscriptionCreatedEvent or SubscriptionUpdatedEvent && stripeEvent.Status is { } status && IsTerminalStatus(status));
}
