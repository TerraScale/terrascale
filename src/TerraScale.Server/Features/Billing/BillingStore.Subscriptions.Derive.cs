using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private static Derived Derive(string userId, AccountSources sources, string? excludedEventId, DateTimeOffset now)
    {
        var rows = sources.Rows;
        if (rows.Count == 0)
        {
            return new Derived(null, null, [], []);
        }

        var customer = AccountCustomer(sources.Account);
        var plans = sources.Plans.ById;
        string? singleSubId = null;
        var multipleSubs = false;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SubscriptionId is not { } subId || row.EventId == excludedEventId)
            {
                continue;
            }

            if (singleSubId is null)
            {
                singleSubId = subId;
            }
            else if (!string.Equals(singleSubId, subId, StringComparison.Ordinal))
            {
                multipleSubs = true;
                break;
            }
        }

        if (singleSubId is null)
        {
            return new Derived(null, null, [], []);
        }

        if (!multipleSubs)
        {
            if (!Belongs(rows, userId, customer, sources, excludedEventId))
            {
                return new Derived(null, null, [], []);
            }

            var state = FromRows(singleSubId, rows, plans, now, excludedEventId);
            return BuildSingleDerived(state);
        }

        var groups = new Dictionary<string, List<EventRow>>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SubscriptionId is not { } subId || row.EventId == excludedEventId)
            {
                continue;
            }

            if (!groups.TryGetValue(subId, out var group))
            {
                group = [];
                groups[subId] = group;
            }

            group.Add(row);
        }

        var states = new List<SubscriptionState>(groups.Count);
        foreach (var pair in groups)
        {
            if (Belongs(pair.Value, userId, customer, sources, null))
            {
                states.Add(FromRows(pair.Key, pair.Value, plans, now));
            }
        }

        return BuildDerived(states);
    }

    private static (Derived Before, Derived After) DerivePair(string userId, AccountSources sources, EventRow targetRow, DateTimeOffset now)
    {
        var rows = sources.Rows;
        if (rows.Count == 0)
        {
            var empty = new Derived(null, null, [], []);
            return (empty, empty);
        }

        var customer = AccountCustomer(sources.Account);
        var plans = sources.Plans.ById;
        var groups = new Dictionary<string, List<EventRow>>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SubscriptionId is not { } subId)
            {
                continue;
            }

            if (!groups.TryGetValue(subId, out var group))
            {
                group = [];
                groups[subId] = group;
            }

            group.Add(row);
        }

        if (groups.Count == 0)
        {
            var empty = new Derived(null, null, [], []);
            return (empty, empty);
        }

        var beforeStates = new List<SubscriptionState>(groups.Count);
        var afterStates = new List<SubscriptionState>(groups.Count);
        foreach (var pair in groups)
        {
            if (string.Equals(pair.Key, targetRow.SubscriptionId, StringComparison.Ordinal))
            {
                if (Belongs(pair.Value, userId, customer, sources, null))
                {
                    afterStates.Add(FromRows(pair.Key, pair.Value, plans, now));
                }

                var hasOther = false;
                for (var i = 0; i < pair.Value.Count; i++)
                {
                    if (pair.Value[i].EventId != targetRow.EventId)
                    {
                        hasOther = true;
                        break;
                    }
                }

                if (hasOther && Belongs(pair.Value, userId, customer, sources, targetRow.EventId))
                {
                    beforeStates.Add(FromRows(pair.Key, pair.Value, plans, now, targetRow.EventId));
                }
            }
            else if (Belongs(pair.Value, userId, customer, sources, null))
            {
                var shared = FromRows(pair.Key, pair.Value, plans, now);
                beforeStates.Add(shared);
                afterStates.Add(shared);
            }
        }

        return (BuildDerived(beforeStates), BuildDerived(afterStates));
    }

    private static Derived BuildSingleDerived(SubscriptionState state)
    {
        var status = MapStripeStatus(state.Status);
        var grants = state.Plan is not null && GrantsPaidPlan(status);
        SubscriptionState[] all = [state];
        SubscriptionState[] granting = grants ? all : [];
        var effective = grants
            ? state
            : state.Plan is not null && state.Status == PastDueStatus ? state : null;
        var shown = effective
            ?? (state.Plan is not null && BlocksCheckout(status) ? state : null);
        return new Derived(effective, shown, granting, all);
    }

    private static Derived BuildDerived(List<SubscriptionState> states)
    {
        if (states.Count == 0)
        {
            return new Derived(null, null, [], []);
        }

        if (states.Count == 1)
        {
            return BuildSingleDerived(states[0]);
        }

        states.Sort(static (a, b) =>
        {
            var cmp = a.Created.CompareTo(b.Created);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.SubscriptionId, b.SubscriptionId);
        });

        List<SubscriptionState>? granting = null;
        SubscriptionState? effectiveGranting = null;
        SubscriptionState? effectivePastDue = null;
        SubscriptionState? shownBlocking = null;
        SubscriptionState? shownIncomplete = null;

        for (var i = 0; i < states.Count; i++)
        {
            var state = states[i];
            if (state.Plan is not { } plan)
            {
                continue;
            }

            var mapped = MapStripeStatus(state.Status);
            if (GrantsPaidPlan(mapped))
            {
                (granting ??= new List<SubscriptionState>(states.Count)).Add(state);
                if (effectiveGranting is null || plan.MonthlyPriceCents > effectiveGranting.Plan!.MonthlyPriceCents)
                {
                    effectiveGranting = state;
                }
            }
            else if (state.Status == PastDueStatus)
            {
                if (effectivePastDue is null || plan.MonthlyPriceCents > effectivePastDue.Plan!.MonthlyPriceCents)
                {
                    effectivePastDue = state;
                }
            }

            if (shownBlocking is null && BlocksCheckout(mapped) && mapped != IncompleteStatus)
            {
                shownBlocking = state;
            }
            else if (shownIncomplete is null && mapped == IncompleteStatus)
            {
                shownIncomplete = state;
            }
        }

        var effective = effectiveGranting ?? effectivePastDue;
        var shown = effective ?? shownBlocking ?? shownIncomplete;
        return new Derived(effective, shown, granting is null ? [] : granting, states);
    }

    private static bool Belongs(
        IReadOnlyList<EventRow> rows,
        string userId,
        string? customer,
        AccountSources sources,
        string? excludedEventId = null)
    {
        EventRow? attributed = null;
        var matchesCustomer = false;
        var allowCustomer = customer is not null && !sources.SharedCustomer(customer);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SubscriptionId is null || row.EventId == excludedEventId)
            {
                continue;
            }

            if (row.UserId is not null && (attributed is null || CompareEventPrecedence(row, attributed) > 0))
            {
                attributed = row;
            }

            if (allowCustomer && !matchesCustomer && row.CustomerId == customer)
            {
                matchesCustomer = true;
            }
        }

        return attributed is not null ? attributed.UserId == userId : matchesCustomer;
    }

    private static SubscriptionState FromRows(
        string subscriptionId,
        IReadOnlyList<EventRow> rows,
        IReadOnlyDictionary<string, PlanInfo> plans,
        DateTimeOffset now,
        string? excludedEventId = null)
    {
        var final = false;
        var hasSubscriptionEvents = false;
        EventRow? latest = null;
        EventRow? latestHeardStatus = null;
        EventRow? plannedStatus = null;
        EventRow? plannedAny = null;
        EventRow? periodStatus = null;
        long? minCreated = null;
        var maxHeardCreated = 0L;
        var anyHeard = false;
        var anyCheckoutPaid = false;
        var maxCheckoutPaidCreated = long.MinValue;
        string? firstCustomerId = null;
        List<long>? storageBreaks = null;

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SubscriptionId is null || row.EventId == excludedEventId)
            {
                continue;
            }

            if (!final && IsTerminalStatus(row.Status))
            {
                final = true;
            }

            var isSub = IsSubscriptionEvent(row.EventType);
            if (isSub)
            {
                hasSubscriptionEvents = true;
            }

            var isStatus = isSub || row.EventType == BridgedEvent;
            if (isStatus)
            {
                if (latest is null || CompareEventPrecedence(row, latest) > 0)
                {
                    latest = row;
                }

                if (row.PeriodEnd is not null && (periodStatus is null || CompareEventPrecedence(row, periodStatus) > 0))
                {
                    periodStatus = row;
                }
            }

            if (row.PlanId is { } planId && plans.ContainsKey(planId))
            {
                if (isStatus && (plannedStatus is null || CompareEventPrecedence(row, plannedStatus) > 0))
                {
                    plannedStatus = row;
                }

                if (plannedAny is null || CompareEventPrecedence(row, plannedAny) > 0)
                {
                    plannedAny = row;
                }
            }

            if (row.EventType != BridgedEvent)
            {
                if (isStatus && (latestHeardStatus is null || CompareEventPrecedence(row, latestHeardStatus) > 0))
                {
                    latestHeardStatus = row;
                }

                var subCreated = row.SubscriptionCreated ?? row.Created;
                if (minCreated is null || subCreated < minCreated.Value)
                {
                    minCreated = subCreated;
                }

                if (!anyHeard || row.Created > maxHeardCreated)
                {
                    maxHeardCreated = row.Created;
                    anyHeard = true;
                }
            }

            if (row.CheckoutPaid)
            {
                anyCheckoutPaid = true;
                if (row.Created > maxCheckoutPaidCreated)
                {
                    maxCheckoutPaidCreated = row.Created;
                }
            }

            if (firstCustomerId is null && row.CustomerId is not null)
            {
                firstCustomerId = row.CustomerId;
            }

            if (EndsStorageGrant(row, plans))
            {
                (storageBreaks ??= []).Add(row.Created);
            }
        }

        var planned = hasSubscriptionEvents ? plannedStatus : plannedAny;
        var period = latest?.PeriodEnd is not null ? latest : periodStatus;
        var newestHeard = latest?.EventType == BridgedEvent ? latestHeardStatus : latest;
        var newestRank = newestHeard is not null ? EventRank(newestHeard.EventType) : 0;

        DateTimeOffset? periodEnd = null;
        long? tieAt = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SubscriptionId is null || row.EventId == excludedEventId)
            {
                continue;
            }

            if (row.PeriodEnd is { } candidateEnd
                && (period is null || ReferenceEquals(row, period) || row == period || row.Created > period.Created)
                && (periodEnd is null || candidateEnd > periodEnd.Value))
            {
                periodEnd = candidateEnd;
            }

            if (tieAt is null
                && newestHeard is not null
                && row.EventType != BridgedEvent
                && row.Created == newestHeard.Created
                && IsStatusRow(row.EventType)
                && EventRank(row.EventType) == newestRank
                && !SameFacts(row, newestHeard))
            {
                tieAt = newestHeard.Created;
            }
        }

        var prepaidExpired = PaymentProviderIds.IsPrepaidProvider(PaymentProviderIds.ProviderOfSubscription(subscriptionId))
            && periodEnd is { } expires && now >= expires;
        final = final || prepaidExpired;

        var checkoutCanActivate = latest is null or { EventType: BridgedEvent, Status: IncompleteStatus, PlanId: null }
            || (latest.Status == IncompleteStatus && anyCheckoutPaid && maxCheckoutPaidCreated >= latest.Created);
        var status = final
            ? CanceledStatus
            : checkoutCanActivate && anyCheckoutPaid ? ActiveStatus : latest?.Status;

        return new SubscriptionState(
            subscriptionId,
            status,
            !final && latest?.CancelAtPeriodEnd == true,
            planned is { PlanId: { } resolved } ? plans[resolved] : null,
            periodEnd,
            minCreated ?? 0,
            firstCustomerId,
            anyHeard ? maxHeardCreated : 0,
            tieAt,
            latest?.EventId,
            minCreated.HasValue,
            storageBreaks is null ? [] : storageBreaks.ToArray());
    }

    private static bool EndsStorageGrant(EventRow row, IReadOnlyDictionary<string, PlanInfo> plans) =>
        (row.PlanId is { } planId && plans.TryGetValue(planId, out var plan) && plan.Slug != "pro")
        || (IsStatusRow(row.EventType) && row.Status is { } status
            && MapStripeStatus(status) is UnpaidStatus or PausedStripeStatus or CanceledStatus);

    private static bool SameFacts(EventRow row, EventRow other) =>
        row.Status == other.Status
        && row.PlanId == other.PlanId
        && row.CancelAtPeriodEnd == other.CancelAtPeriodEnd
        && row.PeriodEnd == other.PeriodEnd;

    private static int CompareEventPrecedence(EventRow a, EventRow b)
    {
        var cmp = IsSubscriptionEvent(a.EventType).CompareTo(IsSubscriptionEvent(b.EventType));
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Created.CompareTo(b.Created);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = EventRank(a.EventType).CompareTo(EventRank(b.EventType));
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = IsReconcileRow(b).CompareTo(IsReconcileRow(a));
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = GrantsPaidPlan(MapStripeStatus(a.Status)).CompareTo(GrantsPaidPlan(MapStripeStatus(b.Status)));
        if (cmp != 0)
        {
            return cmp;
        }

        return string.CompareOrdinal(a.EventId, b.EventId);
    }

    private static int EventRank(string type) =>
        type == BridgedEvent ? -1
        : type == SubscriptionCreatedEvent ? 0
        : type == SubscriptionDeletedEvent ? 2
        : 1;

    private static SubscriptionState? DocumentState(StoredDocument account) =>
        OptionalString(account.Data, "stripe_subscription_id") is { Length: > 0 } subscriptionId
            ? new SubscriptionState(
                subscriptionId,
                OptionalString(account.Data, "status"),
                OptionalBool(account.Data, "cancel_at_period_end") ?? false,
                null,
                OptionalDate(account.Data, "current_period_end"),
                0,
                OptionalString(account.Data, "stripe_customer_id"))
            : null;

    private static bool BlocksCheckout(string status) =>
        status is ActiveStatus or TrialingStatus or PastDueStatus or UnpaidStatus or PausedStripeStatus or IncompleteStatus;

    private static bool IsTerminalStatus(string? status) =>
        status is CanceledStatus or IncompleteExpiredStripeStatus;
}
