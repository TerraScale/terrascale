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
        ["unpaid"] = UnpaidStatus,
        ["paused"] = PausedStripeStatus,
        ["canceled"] = CanceledStatus,
        ["incomplete"] = IncompleteStatus,
        ["incomplete_expired"] = CanceledStatus,
    }.ToFrozenDictionary(StringComparer.Ordinal);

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

    private ValueTask<WebhookProcessOutcome> ProcessRecordedEventAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (_cache.IsKnownProcessedEvent(stripeEvent.Id))
        {
            return AlreadyProcessedAsync(stripeEvent, resolvedUser: null, cancellationToken);
        }

        return StoreEventAsync(stripeEvent, _cache.CaptureKnownEventsEpoch(), cancellationToken);
    }

    private async ValueTask<WebhookProcessOutcome> AlreadyProcessedAsync(
        VerifiedStripeEvent stripeEvent,
        EventUser? resolvedUser,
        CancellationToken cancellationToken)
    {
        var user = resolvedUser is { } known
            ? (EventUserOutcome)known
            : await EventUserAsync(stripeEvent, cancellationToken);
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
        if (PlatformStorage.IsSplit)
        {
            var exists = await UserExistsAsync(userId, cancellationToken);
            switch (exists)
            {
                case false:
                    return (IReadOnlyList<SubscriptionNotice>)[MissingAccount(userId, subscriptionId, stripeEvent.CustomerId, EventStatus(stripeEvent))];
                case BillingStorageError s:
                    return s;
                case true:
                    break;
            }
        }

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

    private async ValueTask<WebhookProcessOutcome> StoreEventAsync(VerifiedStripeEvent stripeEvent, long knownEventsEpoch, CancellationToken cancellationToken)
    {
        var plans = await LoadCachedPlansAsync(cancellationToken);
        return plans switch
        {
            CachedPlans known => await StoreLinkedEventAsync(stripeEvent, known, knownEventsEpoch, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<WebhookProcessOutcome> StoreLinkedEventAsync(
        VerifiedStripeEvent stripeEvent,
        CachedPlans plans,
        long knownEventsEpoch,
        CancellationToken cancellationToken)
    {
        var user = await EventUserAsync(stripeEvent, cancellationToken);
        return user switch
        {
            EventUser linked => await InsertEventAsync(stripeEvent, Extract(stripeEvent, linked.UserId, plans), linked, knownEventsEpoch, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<EventUserOutcome> EventUserAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        if (stripeEvent.UserId is { Length: > 0 } known)
        {
            return Identifiers.IsValidDocumentId(known)
                ? new EventUser(known)
                : new EventUser(null);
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
        EventUser linked,
        long knownEventsEpoch,
        CancellationToken cancellationToken)
    {
        if (extracted.Row is { SubscriptionId: not null, UserId: { } gatedUserId })
        {
            await using var lease = await _accountGates.AcquireAsync(gatedUserId, cancellationToken);
            return await InsertEventBodyAsync(stripeEvent, extracted, linked, knownEventsEpoch, gateHeld: true, cancellationToken);
        }

        return await InsertEventBodyAsync(stripeEvent, extracted, linked, knownEventsEpoch, gateHeld: false, cancellationToken);
    }

    private async ValueTask<WebhookProcessOutcome> InsertEventBodyAsync(
        VerifiedStripeEvent stripeEvent,
        ExtractedEvent extracted,
        EventUser linked,
        long knownEventsEpoch,
        bool gateHeld,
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
            StoredDocument => await RememberAndApplyAsync(stripeEvent, extracted, linked.SharedCustomer, knownEventsEpoch, gateHeld, cancellationToken),
            UniqueConstraintFailure => await RememberAndAlreadyProcessedAsync(stripeEvent, linked, knownEventsEpoch, cancellationToken),
            ForeignKeyFailure fk => Failed(fk),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private ValueTask<WebhookProcessOutcome> RememberAndApplyAsync(
        VerifiedStripeEvent stripeEvent,
        ExtractedEvent extracted,
        bool sharedCustomer,
        long knownEventsEpoch,
        bool gateHeld,
        CancellationToken cancellationToken)
    {
        _cache.RememberProcessedEvent(stripeEvent.Id, knownEventsEpoch);
        return AppliedAsync(stripeEvent, extracted, sharedCustomer, gateHeld, cancellationToken);
    }

    private ValueTask<WebhookProcessOutcome> RememberAndAlreadyProcessedAsync(
        VerifiedStripeEvent stripeEvent,
        EventUser linked,
        long knownEventsEpoch,
        CancellationToken cancellationToken)
    {
        _cache.RememberProcessedEvent(stripeEvent.Id, knownEventsEpoch);
        return AlreadyProcessedAsync(stripeEvent, linked, cancellationToken);
    }

    private async ValueTask<WebhookProcessOutcome> AppliedAsync(
        VerifiedStripeEvent stripeEvent,
        ExtractedEvent extracted,
        bool sharedCustomer,
        bool gateHeld,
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

        var refresh = gateHeld
            ? await RefreshAccountLockedAsync(userId, extracted.Row, cancellationToken)
            : await RefreshAccountAsync(userId, extracted.Row, cancellationToken);
        return new WebhookApplied(stripeEvent.Id, stripeEvent.Type, refresh.Transition, [.. planNotices, .. refresh.Notices]);
    }

    private async ValueTask<AccountRefresh> RefreshAccountAsync(string userId, EventRow row, CancellationToken cancellationToken)
    {
        await using var lease = await _accountGates.AcquireAsync(userId, cancellationToken);
        return await RefreshAccountLockedAsync(userId, row, cancellationToken);
    }

    private async ValueTask<AccountRefresh> RefreshAccountLockedAsync(string userId, EventRow row, CancellationToken cancellationToken)
    {
        if (PlatformStorage.IsSplit)
        {
            var exists = await UserExistsAsync(userId, cancellationToken);
            switch (exists)
            {
                case false when row.SubscriptionId is { } subId:
                    return new AccountRefresh(null, [MissingAccount(userId, subId, row.CustomerId, row.Status)]);
                case false:
                    return Skipped(userId, row, $"User '{userId}' not found.");
                case BillingStorageError s:
                    return Skipped(userId, row, s.Message);
                case true:
                    break;
            }
        }

        var account = await EnsureSubscriptionDocLockedAsync(userId, cancellationToken);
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
        var (before, after) = DerivePair(userId, sources, row, timeProvider.GetUtcNow());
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
        await EndRequestBudgetAsync(previous.Billing, next.Billing, cancellationToken);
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

    private static BillingTransition? Transition(SubscriptionInfo previous, SubscriptionInfo current) =>
        previous.PlanSlug == current.PlanSlug
        && previous.Status == current.Status
        && previous.CancelAtPeriodEnd == current.CancelAtPeriodEnd
        && previous.CurrentPeriodEnd == current.CurrentPeriodEnd
            ? null
            : new(
                current.UserId,
                previous.PlanSlug,
                previous.PlanName,
                current.PlanSlug,
                current.PlanName,
                previous.Status,
                current.Status,
                previous.CancelAtPeriodEnd,
                current.CancelAtPeriodEnd,
                current.CurrentPeriodEnd) { SubscriptionId = current.StripeSubscriptionId ?? previous.StripeSubscriptionId };

    private static string MapStripeStatus(string? stripeStatus) =>
        stripeStatus is { } value && StripeStatusMap.TryGetValue(value, out var mapped) ? mapped : IncompleteStatus;

    private static string DocumentStatus(string shownStatus) =>
        shownStatus is UnpaidStatus or PausedStripeStatus ? PastDueStatus : shownStatus;
}
