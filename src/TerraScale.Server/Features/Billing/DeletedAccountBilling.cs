using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct DeletedAccountSettled;

public readonly record struct DeletedAccountUnsettled(string Reason, bool StorageFailed);

public readonly union DeletedSettleOutcome(DeletedAccountSettled, DeletedAccountUnsettled);

public readonly record struct DeletedAccountSwept(int Asked, int Cancelled);

public readonly record struct DeletedAccountNotDeleted;

public readonly record struct DeletedAccountRefused(int Asked, string Reason);

public readonly record struct DeletedAccountHalted(int Asked, string Reason);

public readonly record struct DeletedAccountStorageFailed(string Reason);

public readonly union DeletedSweepOutcome(DeletedAccountSwept, DeletedAccountNotDeleted, DeletedAccountRefused, DeletedAccountHalted, DeletedAccountStorageFailed);

public sealed partial class DeletedAccountBilling(
    BillingStore billingStore,
    StripeAdapter stripe,
    AuthLedger ledger,
    ILogger<DeletedAccountBilling> logger)
{
    private const string EventAfterDeletion = "a Stripe event for it arrived after the account was deleted";
    private const string CheckoutAfterDeletion = "the account was deleted while a checkout session it opened could still complete";
    private const string NoStripeEvent = "none (reconciler sweep)";

    private readonly record struct SweepStep(int Asked, int Cancelled, DeletedSweepOutcome? Done);

    public async ValueTask<DeletedSettleOutcome> SettleAsync(SubscriptionOfMissingAccount notice, string eventId, CancellationToken cancellationToken)
    {
        var deleted = await ledger.UserDeletionAsync(notice.UserId, cancellationToken);
        return deleted switch
        {
            UserDeletedAt at => await SettleDeletedAsync(notice, eventId, at.At, cancellationToken),
            UserNotDeleted => Unknown(notice, eventId),
            SystemStorageError s => new DeletedAccountUnsettled(s.Message, true),
        };
    }

    private DeletedAccountSettled Unknown(SubscriptionOfMissingAccount notice, string eventId)
    {
        LogUnknownAccount(logger, eventId, notice.SubscriptionId, notice.CustomerId ?? "none", notice.UserId);
        return new DeletedAccountSettled();
    }

    private async ValueTask<DeletedSettleOutcome> SettleDeletedAsync(SubscriptionOfMissingAccount notice, string eventId, DateTimeOffset deletedAt, CancellationToken cancellationToken)
    {
        if (notice.Status is "canceled" or "incomplete_expired" || !PaymentProviderIds.IsStripeSubscription(notice.SubscriptionId))
        {
            return new DeletedAccountSettled();
        }

        var customers = await billingStore.AccountCustomersAsync(notice.UserId, deletedAt, cancellationToken);
        return customers switch
        {
            AccountCustomers known when notice.CustomerId is { } customer && known.CustomerIds.Contains(customer, StringComparer.Ordinal) =>
                await CancelAsync(notice.UserId, notice.SubscriptionId, customer, eventId, EventAfterDeletion, cancellationToken),
            AccountCustomers => Foreign(notice, eventId),
            BillingStorageError s => new DeletedAccountUnsettled(s.Message, true),
        };
    }

    private DeletedAccountSettled Foreign(SubscriptionOfMissingAccount notice, string eventId)
    {
        LogForeignCustomer(logger, eventId, notice.SubscriptionId, notice.CustomerId ?? "none", notice.UserId);
        return new DeletedAccountSettled();
    }

    private async ValueTask<DeletedSettleOutcome> CancelAsync(string userId, string subscriptionId, string customerId, string eventId, string reason, CancellationToken cancellationToken)
    {
        var cancelled = await stripe.CancelSubscriptionAsync(subscriptionId, customerId, $"gone-{userId}", cancellationToken);
        return cancelled switch
        {
            SubscriptionCancelled done => Cancelled(userId, done, customerId, eventId, reason),
            StripeNotConfigured nc => Unsettled(userId, subscriptionId, customerId, eventId, nc.Message),
            StripeApiFailure f => Unsettled(userId, subscriptionId, customerId, eventId, f.Message),
        };
    }

    private DeletedAccountSettled Cancelled(string userId, SubscriptionCancelled done, string customerId, string eventId, string reason)
    {
        LogCancelled(logger, eventId, done.SubscriptionId, customerId, userId, done.Status, reason);
        return new DeletedAccountSettled();
    }

    private DeletedAccountUnsettled Unsettled(string userId, string subscriptionId, string customerId, string eventId, string reason)
    {
        LogNotCancelled(logger, eventId, subscriptionId, customerId, userId, reason);
        return new DeletedAccountUnsettled(reason, false);
    }

    public async ValueTask<DeletedSweepOutcome> SweepAsync(
        string userId,
        IReadOnlyList<string> customers,
        Func<CancellationToken, ValueTask> pace,
        CancellationToken cancellationToken)
    {
        var deleted = await ledger.IsUserDeletedAsync(userId, cancellationToken);
        return deleted switch
        {
            true => await SweepCustomersAsync(userId, customers, pace, cancellationToken),
            false => new DeletedAccountNotDeleted(),
            SystemStorageError s => new DeletedAccountStorageFailed(s.Message),
        };
    }

    private async ValueTask<DeletedSweepOutcome> SweepCustomersAsync(
        string userId,
        IReadOnlyList<string> customers,
        Func<CancellationToken, ValueTask> pace,
        CancellationToken cancellationToken)
    {
        var step = new SweepStep(0, 0, null);
        foreach (var customer in customers)
        {
            step = await SweepCustomerAsync(userId, customer, step, pace, cancellationToken);
            if (step.Done is { } done)
            {
                return done;
            }
        }

        return new DeletedAccountSwept(step.Asked, step.Cancelled);
    }

    private async ValueTask<SweepStep> SweepCustomerAsync(
        string userId,
        string customerId,
        SweepStep step,
        Func<CancellationToken, ValueTask> pace,
        CancellationToken cancellationToken)
    {
        await pace(cancellationToken);
        var expired = await stripe.ExpireOpenCheckoutSessionsAsync(customerId, userId, false, cancellationToken);
        var asked = step.Asked + 1;
        return expired switch
        {
            CheckoutSessionsExpired => await CancelLabelledAsync(userId, customerId, step with { Asked = asked }, pace, cancellationToken),
            StripeCustomerNotVisible => step with { Asked = asked },
            StripeOwnerFailure refused => step with { Done = new DeletedAccountRefused(asked, refused.Reason) },
            StripeNotConfigured nc => step with { Done = new DeletedAccountHalted(asked, nc.Message) },
            StripeApiFailure f => step with { Done = new DeletedAccountHalted(asked, f.Message) },
        };
    }

    private async ValueTask<SweepStep> CancelLabelledAsync(
        string userId,
        string customerId,
        SweepStep step,
        Func<CancellationToken, ValueTask> pace,
        CancellationToken cancellationToken)
    {
        await pace(cancellationToken);
        var listed = await stripe.ListSubscriptionsBeforeDeletionAsync(customerId, cancellationToken);
        var asked = step.Asked + 1;
        return listed switch
        {
            StripeCustomerSubscriptions found => await CancelEachAsync(
                userId,
                customerId,
                [.. found.Items.Where(item => !item.Ended && item.UserId == userId).Select(static item => item.SubscriptionId)],
                step with { Asked = asked },
                pace,
                cancellationToken),
            StripeCustomerNotVisible => step with { Asked = asked },
            StripeOwnerFailure refused => step with { Done = new DeletedAccountRefused(asked, refused.Reason) },
            StripeNotConfigured nc => step with { Done = new DeletedAccountHalted(asked, nc.Message) },
            StripeApiFailure f => step with { Done = new DeletedAccountHalted(asked, f.Message) },
        };
    }

    private async ValueTask<SweepStep> CancelEachAsync(
        string userId,
        string customerId,
        string[] subscriptionIds,
        SweepStep step,
        Func<CancellationToken, ValueTask> pace,
        CancellationToken cancellationToken)
    {
        var current = step;
        foreach (var subscriptionId in subscriptionIds)
        {
            await pace(cancellationToken);
            current = After(current, await CancelAsync(userId, subscriptionId, customerId, NoStripeEvent, CheckoutAfterDeletion, cancellationToken));
            if (current.Done is not null)
            {
                return current;
            }
        }

        return current;
    }

    private static SweepStep After(SweepStep current, DeletedSettleOutcome settled) =>
        settled switch
        {
            DeletedAccountSettled => current with { Asked = current.Asked + 1, Cancelled = current.Cancelled + 1 },
            DeletedAccountUnsettled failed => current with { Asked = current.Asked + 1, Done = new DeletedAccountHalted(current.Asked + 1, failed.Reason) },
        };

    [LoggerMessage(EventId = 7692, Level = LogLevel.Error, Message = "Stripe event {StripeEventId}: cancelled Stripe subscription {SubscriptionId} on customer {CustomerId} of deleted account {UserId} (Stripe status now {Status}) because {Reason}")]
    private static partial void LogCancelled(ILogger logger, string stripeEventId, string subscriptionId, string customerId, string userId, string status, string reason);

    [LoggerMessage(EventId = 7693, Level = LogLevel.Error, Message = "Stripe event {StripeEventId}: Stripe subscription {SubscriptionId} on customer {CustomerId} belongs to deleted account {UserId} and could not be cancelled: {Reason}. It is retried when Stripe sends the event again and by the reconciler while the account's checkout sessions could still complete; cancel it in Stripe if this repeats")]
    private static partial void LogNotCancelled(ILogger logger, string stripeEventId, string subscriptionId, string customerId, string userId, string reason);

    [LoggerMessage(EventId = 7694, Level = LogLevel.Error, Message = "Stripe event {StripeEventId}: Stripe subscription {SubscriptionId} on customer {CustomerId} names deleted account {UserId}, but that account never carried this customer, so it was not cancelled. Cancel or attribute it in Stripe")]
    private static partial void LogForeignCustomer(ILogger logger, string stripeEventId, string subscriptionId, string customerId, string userId);

    [LoggerMessage(EventId = 7695, Level = LogLevel.Warning, Message = "Stripe event {StripeEventId}: Stripe subscription {SubscriptionId} on customer {CustomerId} names account {UserId}, which this node does not have and has no deletion record of, so nothing was cancelled. An account created on another node appears here once replication catches up")]
    private static partial void LogUnknownAccount(ILogger logger, string stripeEventId, string subscriptionId, string customerId, string userId);
}
