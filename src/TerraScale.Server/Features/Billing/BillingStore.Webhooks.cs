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
        ["unpaid"] = UnpaidStatus,
        ["paused"] = PausedStripeStatus,
        ["canceled"] = CanceledStatus,
        ["incomplete"] = IncompleteStatus,
        ["incomplete_expired"] = CanceledStatus,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly union EventSeenOutcome(bool, BillingStorageError);

    private readonly record struct EventUser(string? UserId, bool SharedCustomer = false);

    private readonly union EventUserOutcome(EventUser, BillingStorageError);

    private readonly record struct AccountRefresh(BillingTransition? Transition, IReadOnlyList<SubscriptionNotice> Notices);

    private readonly union MissingAccountOutcome(IReadOnlyList<SubscriptionNotice>, BillingStorageError);

    public async ValueTask<WebhookProcessOutcome> ProcessWebhookEventAsync(
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        if (stripeEvent is { SubscriptionId.Length: > 0, Invoice: { } invoice }
            && (stripeEvent.Type == InvoicePaidEvent || stripeEvent is { Type: InvoicePaymentSucceededEvent, Status: PaidPaymentStatus }))
        {
            var review = await QueueInvoiceReviewAsync(stripeEvent, invoice, cancellationToken);
            return review switch
            {
                ReviewQueued => await ProcessRecordedEventAsync(stripeEvent, cancellationToken),
                BillingStorageError failure => failure,
            };
        }

        return await ProcessRecordedEventAsync(stripeEvent, cancellationToken);
    }

    private async ValueTask<WebhookProcessOutcome> ProcessRecordedEventAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        var seen = await HasBillingEventAsync(stripeEvent.Id, cancellationToken);
        return seen switch
        {
            true => await AlreadyProcessedAsync(stripeEvent, cancellationToken),
            false => await StoreEventAsync(stripeEvent, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> AlreadyProcessedAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        var user = await EventUserAsync(stripeEvent, cancellationToken);
        var missing = user switch
        {
            EventUser { UserId: { } userId } when stripeEvent.SubscriptionId is { Length: > 0 } subscriptionId && AffectsSubscription(stripeEvent.Type) =>
                await MissingAccountNoticesAsync(userId, subscriptionId, stripeEvent, cancellationToken),
            EventUser => (IReadOnlyList<SubscriptionNotice>)[],
            BillingStorageError s => s,
        };
        return missing switch
        {
            IReadOnlyList<SubscriptionNotice> notices => new WebhookAlreadyProcessed(stripeEvent.Id, stripeEvent.Type, notices),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<MissingAccountOutcome> MissingAccountNoticesAsync(
        string userId,
        string subscriptionId,
        VerifiedStripeEvent stripeEvent,
        CancellationToken cancellationToken)
    {
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument => (IReadOnlyList<SubscriptionNotice>)[],
            BillingNotFound => (IReadOnlyList<SubscriptionNotice>)[MissingAccount(userId, subscriptionId, stripeEvent.CustomerId, EventStatus(stripeEvent))],
            BillingStorageError s => s,
        };
    }

    private static string? EventStatus(VerifiedStripeEvent stripeEvent) =>
        IsSubscriptionEvent(stripeEvent.Type)
            ? stripeEvent.Type == SubscriptionDeletedEvent ? CanceledStatus : stripeEvent.Status
            : null;

    private static SubscriptionOfMissingAccount MissingAccount(string userId, string subscriptionId, string? customerId, string? status) =>
        new(userId, subscriptionId, customerId, status);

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
            EventUser linked => await InsertEventAsync(stripeEvent, Extract(stripeEvent, linked.UserId, plans), linked.SharedCustomer, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<EventUserOutcome> EventUserAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.UserId is { Length: > 0 } known)
        {
            return new EventUser(known);
        }

        return AffectsSubscription(stripeEvent.Type)
            && stripeEvent.SubscriptionId is { Length: > 0 } subscriptionId
            && stripeEvent.CustomerId is { Length: > 0 } customer
                ? await UnlabelledEventUserAsync(subscriptionId, customer, cancellationToken)
                : new EventUser(null);
    }

    private async ValueTask<WebhookProcessOutcome> InsertEventAsync(
        VerifiedStripeEvent stripeEvent,
        ExtractedEvent extracted,
        bool sharedCustomer,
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
            StoredDocument => await AppliedAsync(stripeEvent, extracted, sharedCustomer, cancellationToken),
            UniqueConstraintFailure => await AlreadyProcessedAsync(stripeEvent, cancellationToken),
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
        bool sharedCustomer,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SubscriptionNotice> planNotices =
        [
            .. extracted is { UnrecognizedPlan: { } reference, Row.SubscriptionId: { } subscriptionId }
                ? [new UnrecognizedSubscriptionPlan(subscriptionId, reference)]
                : Array.Empty<SubscriptionNotice>(),
            .. sharedCustomer && extracted.Row is { SubscriptionId: { } unattributed, CustomerId: { } customer }
                ? [new UnattributedSubscriptionEvent(unattributed, customer)]
                : Array.Empty<SubscriptionNotice>(),
        ];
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
            BillingNotFound when row.SubscriptionId is { } subscriptionId => new AccountRefresh(null, [MissingAccount(userId, subscriptionId, row.CustomerId, row.Status)]),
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
        var now = timeProvider.GetUtcNow();
        var before = Derive(userId, sources, row.EventId, now);
        var after = Derive(userId, sources, null, now);
        return (View(userId, sources, before), View(userId, sources, after)) switch
        {
            (AccountView previous, AccountView next) => await ProjectViewAsync(userId, account, row, previous, next, DuplicateNotices(userId, before, after), cancellationToken),
            (BillingStorageError s, AccountView) => Skipped(userId, row, s.Message),
            (AccountView, BillingStorageError s) => Skipped(userId, row, s.Message),
            (BillingStorageError s, BillingStorageError) => Skipped(userId, row, s.Message),
        };
    }

    private async ValueTask<AccountRefresh> ProjectViewAsync(
        string userId,
        StoredDocument account,
        EventRow row,
        AccountView previous,
        AccountView next,
        IReadOnlyList<SubscriptionNotice> notices,
        CancellationToken cancellationToken)
    {
        if (await WriteProjectionAsync(account, next, row, cancellationToken) is { } reason)
        {
            LogProjectionSkipped(logger, userId, row.EventId, reason);
        }

        await ReviewDepartingUsageAsync(previous.Billing, next.Billing, cancellationToken);
        await EndStorageGrantAsync(previous.Billing, next.Billing, cancellationToken);
        return new AccountRefresh(Transition(previous.Billing.Subscription, next.Billing.Subscription), notices);
    }

    private AccountRefresh Skipped(string userId, EventRow row, string reason)
    {
        LogProjectionSkipped(logger, userId, row.EventId, reason);
        return new AccountRefresh(null, []);
    }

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

    private static string DocumentStatus(string shownStatus) =>
        shownStatus is UnpaidStatus or PausedStripeStatus ? PastDueStatus : shownStatus;
}
