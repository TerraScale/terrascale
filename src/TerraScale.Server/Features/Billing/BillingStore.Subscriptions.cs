using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed record LiveSubscription(string SubscriptionId, string? CustomerId);

public sealed record AccountBilling(
    SubscriptionInfo Subscription,
    PlanInfo Effective,
    bool BlocksCheckout,
    IReadOnlyList<LiveSubscription> LiveSubscriptions,
    bool SharedCustomer = false);

public readonly union AccountBillingOutcome(AccountBilling, BillingNotFound, BillingStorageError);

public sealed partial class BillingStore
{
    private const string PausedStripeStatus = "paused";
    private const string IncompleteExpiredStripeStatus = "incomplete_expired";
    private const int RowPageSize = 1000;
    private const int MaxInValues = 500;

    private sealed record SubscriptionState(
        string SubscriptionId,
        string? Status,
        bool CancelAtPeriodEnd,
        PlanInfo? Plan,
        DateTimeOffset? PeriodEnd,
        long Created,
        string? CustomerId,
        long LastHeard = 0,
        long? TieAt = null,
        string? LatestStatusEventId = null,
        bool StripeKnown = false);

    private sealed record AccountSources(StoredDocument? Account, IReadOnlyList<PlanInfo> Plans, IReadOnlyList<EventRow> Rows, IReadOnlySet<string>? Shared = null)
    {
        public bool SharedCustomer(string? customerId) => customerId is { } id && Shared is { } shared && shared.Contains(id);
    }

    private readonly union AccountSourcesOutcome(AccountSources, BillingStorageError);

    private readonly union DocumentsOutcome(IReadOnlyList<StoredDocument>, BillingStorageError);

    private readonly record struct Derived(SubscriptionState? Effective, SubscriptionState? Shown, IReadOnlyList<SubscriptionState> Granting, IReadOnlyList<SubscriptionState> All);

    private readonly record struct AccountView(AccountBilling Billing, PlanInfo ShownPlan);

    private readonly union AccountViewOutcome(AccountView, BillingStorageError);

    public async ValueTask<AccountBillingOutcome> GetAccountBillingAsync(string userId, bool provision, CancellationToken cancellationToken)
    {
        var account = provision
            ? await EnsureSubscriptionDocAsync(userId, cancellationToken)
            : await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await CustomerAccessAsync(await ToAccountBillingAsync(userId, doc, cancellationToken), cancellationToken),
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountBillingOutcome> CustomerAccessAsync(AccountBillingOutcome billing, CancellationToken cancellationToken) =>
        billing switch
        {
            AccountBilling { Subscription: { StripeCustomerId: { Length: > 0 } customerId } info } account =>
                (await CustomerCarriersAsync(info.UserId, customerId, cancellationToken)) switch
                {
                    CustomerSoleCarrier => account,
                    CustomerShared => account with { Subscription = info with { StripeCustomerId = null }, SharedCustomer = true },
                    BillingStorageError s => s,
                },
            AccountBilling account => account,
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };

    public async ValueTask<AccountBillingOutcome> ReadAccountBillingAsync(string userId, CancellationToken cancellationToken)
    {
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await ToAccountBillingAsync(userId, doc, cancellationToken),
            BillingNotFound => await ToAccountBillingAsync(userId, null, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountBillingOutcome> ToAccountBillingAsync(string userId, StoredDocument? account, CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        var view = sources switch
        {
            AccountSources found => View(userId, found, Derive(userId, found, null)),
            BillingStorageError s => s,
        };
        return view switch
        {
            AccountView ready when account is { } doc && ProjectionDiffers(doc, ready) => await ReprojectAsync(userId, ready.Billing, cancellationToken),
            AccountView ready => ready.Billing,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountBillingOutcome> ReprojectAsync(string userId, AccountBilling seen, CancellationToken cancellationToken)
    {
        await using var lease = await _accountGates.AcquireAsync(userId, cancellationToken);
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await ReprojectDocumentAsync(userId, doc, seen, cancellationToken),
            BillingNotFound => seen,
            BillingStorageError s => Unprojected(userId, null, s.Message, seen),
        };
    }

    private async ValueTask<AccountBillingOutcome> ReprojectDocumentAsync(
        string userId,
        StoredDocument account,
        AccountBilling seen,
        CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        var view = sources switch
        {
            AccountSources found => View(userId, found, Derive(userId, found, null)),
            BillingStorageError s => s,
        };
        return view switch
        {
            AccountView fresh => await WriteProjectionAsync(account, fresh, null, cancellationToken) is { } reason
                ? Unprojected(userId, null, reason, fresh.Billing)
                : fresh.Billing,
            BillingStorageError s => Unprojected(userId, null, s.Message, seen),
        };
    }

    private AccountBilling Unprojected(string userId, string? eventId, string reason, AccountBilling billing)
    {
        LogProjectionSkipped(logger, userId, eventId ?? "read", reason);
        return billing;
    }

    private static AccountViewOutcome View(string userId, AccountSources sources, Derived derived)
    {
        if (derived.Effective is { Plan: { } paid } effective)
        {
            return new AccountView(Describe(userId, sources, derived, Show(userId, sources.Account, effective, paid), paid), paid);
        }

        return sources.Plans.FirstOrDefault(static plan => plan.Slug == FreePlanSlug) switch
        {
            { } free when derived.Shown is { } pending && MapStripeStatus(pending.Status) == IncompleteStatus =>
                new AccountView(Describe(userId, sources, derived, Pending(userId, sources.Account, pending, free), free), free),
            { } free when derived.Shown is { Plan: { } shownPlan } shown =>
                new AccountView(Describe(userId, sources, derived, Show(userId, sources.Account, shown, shownPlan), free), shownPlan),
            { } free => new AccountView(Describe(userId, sources, derived, FreeInfo(userId, sources.Account, free), free), free),
            null => new BillingStorageError("Default free plan is missing."),
        };
    }

    private static AccountBilling Describe(string userId, AccountSources sources, Derived derived, SubscriptionInfo shown, PlanInfo effective) =>
        new(
            shown with { StripeCustomerId = CustomerOf(sources, derived.All), UserId = userId },
            effective,
            derived.All.Any(static state => (state.Plan is not null || state.Status is not null) && BlocksCheckout(MapStripeStatus(state.Status))),
            [.. derived.All.Where(static state => !IsTerminalStatus(state.Status)).Select(state => new LiveSubscription(state.SubscriptionId, state.CustomerId ?? AccountCustomer(sources.Account)))]);

    private static SubscriptionInfo Show(string userId, StoredDocument? account, SubscriptionState state, PlanInfo plan) =>
        new(
            account?.Id ?? string.Empty,
            userId,
            plan.Slug,
            plan.Name,
            MapStripeStatus(state.Status),
            state.CustomerId,
            state.SubscriptionId,
            state.PeriodEnd,
            state.CancelAtPeriodEnd,
            plan.Limits);

    private static SubscriptionInfo Pending(string userId, StoredDocument? account, SubscriptionState state, PlanInfo free) =>
        new(account?.Id ?? string.Empty, userId, free.Slug, free.Name, IncompleteStatus, state.CustomerId, state.SubscriptionId, null, false, free.Limits);

    private static SubscriptionInfo FreeInfo(string userId, StoredDocument? account, PlanInfo free) =>
        new(account?.Id ?? string.Empty, userId, free.Slug, free.Name, ActiveStatus, null, null, null, false, free.Limits);

    private static string? AccountCustomer(StoredDocument? account) =>
        account is { } doc ? OptionalString(doc.Data, "stripe_customer_id") : null;

    private static string? CustomerOf(AccountSources sources, IReadOnlyList<SubscriptionState> states) =>
        AccountCustomer(sources.Account) ?? states.Select(static state => state.CustomerId).FirstOrDefault(id => id is not null && !sources.SharedCustomer(id));

    private async ValueTask<AccountSourcesOutcome> ReadAccountSourcesAsync(string userId, StoredDocument? account, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        return plans switch
        {
            IReadOnlyList<PlanInfo> known => await ReadOwnedRowsAsync(userId, account, known, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountSourcesOutcome> ReadOwnedRowsAsync(
        string userId,
        StoredDocument? account,
        IReadOnlyList<PlanInfo> plans,
        CancellationToken cancellationToken)
    {
        var direct = await ReadEventDocumentsAsync(Eq(RowUserField, userId), null, [], cancellationToken);
        return direct switch
        {
            IReadOnlyList<StoredDocument> docs => await ReadCustomerRowsAsync(userId, account, plans, docs, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountSourcesOutcome> ReadCustomerRowsAsync(
        string userId,
        StoredDocument? account,
        IReadOnlyList<PlanInfo> plans,
        IReadOnlyList<StoredDocument> direct,
        CancellationToken cancellationToken)
    {
        if (AccountCustomer(account) is not { } customer)
        {
            return await ReadForeignRowsAsync(userId, account, plans, [.. direct.Select(RowFromDocument).OfType<EventRow>()], cancellationToken);
        }

        var byCustomer = await ReadEventDocumentsAsync(Eq(RowCustomerField, customer), null, [], cancellationToken);
        return byCustomer switch
        {
            IReadOnlyList<StoredDocument> docs => await ReadForeignRowsAsync(
                userId,
                account,
                plans,
                [.. direct.Concat(docs).DistinctBy(static doc => doc.Id, StringComparer.Ordinal).Select(RowFromDocument).OfType<EventRow>()],
                cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountSourcesOutcome> ReadForeignRowsAsync(
        string userId,
        StoredDocument? account,
        IReadOnlyList<PlanInfo> plans,
        List<EventRow> rows,
        CancellationToken cancellationToken)
    {
        var customer = AccountCustomer(account);
        var foreign = rows
            .Where(row => row.SubscriptionId is not null && row.CustomerId != customer)
            .Select(static row => row.SubscriptionId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (foreign.Length > MaxInValues && FirstLimitHit($"foreign:{userId}"))
        {
            LogForeignLimit(logger, userId, foreign.Length, MaxInValues);
        }

        if (foreign.Length == 0)
        {
            return await ReadUnextractedRowsAsync(userId, account, plans, rows, cancellationToken);
        }

        var values = BuildElement(writer =>
        {
            writer.WriteStartArray();
            foreach (var subscriptionId in foreign.Take(MaxInValues))
            {
                writer.WriteStringValue(subscriptionId);
            }

            writer.WriteEndArray();
        });
        var more = await ReadEventDocumentsAsync(new FilterNode(FilterOperator.In, RowSubscriptionField, values), null, [], cancellationToken);
        return more switch
        {
            IReadOnlyList<StoredDocument> docs => await ReadUnextractedRowsAsync(
                userId,
                account,
                plans,
                [.. rows, .. docs.Select(RowFromDocument).OfType<EventRow>()],
                cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountSourcesOutcome> ReadUnextractedRowsAsync(
        string userId,
        StoredDocument? account,
        IReadOnlyList<PlanInfo> plans,
        List<EventRow> rows,
        CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            BillingEventsCol,
            new QueryRequest(Where: Unextracted(), Sort: [new SortSpec("id", SortDirection.Desc)], Limit: RowPageSize, IncludeTotal: false),
            cancellationToken);
        if (res is QueryResponse { Items.Count: RowPageSize } && FirstLimitHit($"unextracted:{userId}"))
        {
            LogUnextractedLimit(logger, userId, RowPageSize);
        }

        return res switch
        {
            QueryResponse r => await SharedThenBridgedAsync(
                userId,
                new AccountSources(account, plans, Owned(userId, AccountCustomer(account), rows, r.Items.Select(doc => RowFromPayload(doc, plans)).OfType<EventRow>())),
                cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private bool FirstLimitHit(string key)
    {
        lock (_limitLock)
        {
            return _limitsLogged.Add(key);
        }
    }

    private static EventRow[] Owned(string userId, string? customer, List<EventRow> stored, IEnumerable<EventRow> parsed)
    {
        var subscriptions = stored.Select(static row => row.SubscriptionId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return
        [
            .. stored
                .Concat(parsed.Where(row => row.SubscriptionId is { } id
                    && (subscriptions.Contains(id) || row.UserId == userId || (customer is not null && row.CustomerId == customer))))
                .DistinctBy(static row => row.EventId, StringComparer.Ordinal),
        ];
    }

    private async ValueTask<DocumentsOutcome> ReadEventDocumentsAsync(
        FilterNode filter,
        string? after,
        IReadOnlyList<StoredDocument> collected,
        CancellationToken cancellationToken)
    {
        var where = after is { } cursor
            ? new FilterNode(FilterOperator.And, Children: [filter, new FilterNode(FilterOperator.Gt, "id", BuildElement(writer => writer.WriteStringValue(cursor)))])
            : filter;
        var res = await engine.QueryAsync(
            Db,
            BillingEventsCol,
            new QueryRequest(Where: where, Sort: [new SortSpec("id")], Select: RowFields, Limit: RowPageSize, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse { Items.Count: RowPageSize } r => await ReadEventDocumentsAsync(filter, r.Items[^1].Id, [.. collected, .. r.Items], cancellationToken),
            QueryResponse r => (IReadOnlyList<StoredDocument>)[.. collected, .. r.Items],
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static Derived Derive(string userId, AccountSources sources, string? excludedEventId)
    {
        var customer = AccountCustomer(sources.Account);
        var plans = PlansById(sources.Plans);
        var ordered = sources.Rows
            .Where(row => row.SubscriptionId is not null && row.EventId != excludedEventId)
            .GroupBy(static row => row.SubscriptionId!, StringComparer.Ordinal)
            .Where(group => Belongs(group, userId, customer, sources))
            .Select(group => FromRows(group.Key, [.. group], plans))
            .OrderBy(static state => state.Created)
            .ThenBy(static state => state.SubscriptionId, StringComparer.Ordinal)
            .ToArray();
        var granting = ordered.Where(static state => state.Plan is not null && GrantsPaidPlan(MapStripeStatus(state.Status))).ToArray();
        var shown = granting.FirstOrDefault()
            ?? ordered.FirstOrDefault(static state => state.Plan is not null && BlocksCheckout(MapStripeStatus(state.Status)) && MapStripeStatus(state.Status) != IncompleteStatus)
            ?? ordered.FirstOrDefault(static state => state.Plan is not null && MapStripeStatus(state.Status) == IncompleteStatus);
        return new Derived(granting.FirstOrDefault(), shown, granting, ordered);
    }

    private static Dictionary<string, PlanInfo> PlansById(IReadOnlyList<PlanInfo> plans) =>
        plans.ToDictionary(static plan => plan.Id, StringComparer.Ordinal);

    private static bool Belongs(IEnumerable<EventRow> rows, string userId, string? customer, AccountSources sources) =>
        rows.Any(row => row.UserId == userId)
        || (customer is not null && !sources.SharedCustomer(customer) && rows.All(static row => row.UserId is null) && rows.Any(row => row.CustomerId == customer));

    private static SubscriptionState FromRows(string subscriptionId, IReadOnlyList<EventRow> rows, Dictionary<string, PlanInfo> plans)
    {
        var final = rows.Any(static row => IsTerminalStatus(row.Status));
        var statusRows = rows
            .Where(static row => IsStatusRow(row.EventType))
            .OrderByDescending(static row => row.Created)
            .ThenByDescending(static row => EventRank(row.EventType))
            .ThenBy(static row => IsReconcileRow(row))
            .ThenByDescending(static row => GrantsPaidPlan(MapStripeStatus(row.Status)))
            .ThenByDescending(static row => row.EventId, StringComparer.Ordinal)
            .ToArray();
        var latest = statusRows.FirstOrDefault();
        var planned = Latest(rows.Where(row => row.PlanId is { } planId && plans.ContainsKey(planId)));
        var heard = rows.Where(static row => row.EventType != BridgedEvent).ToArray();
        var checkoutCanActivate = latest is null or { EventType: BridgedEvent, Status: IncompleteStatus, PlanId: null };
        var status = final
            ? CanceledStatus
            : checkoutCanActivate && rows.Any(static row => row.CheckoutPaid) ? ActiveStatus : latest?.Status;
        return new SubscriptionState(
            subscriptionId,
            status,
            !final && latest?.CancelAtPeriodEnd == true,
            planned is { PlanId: { } resolved } ? plans[resolved] : null,
            rows.Max(static row => row.PeriodEnd),
            heard.Length > 0 ? heard.Min(static row => row.SubscriptionCreated ?? row.Created) : 0,
            rows.Select(static row => row.CustomerId).FirstOrDefault(static id => id is not null),
            heard.Length > 0 ? heard.Max(static row => row.Created) : 0,
            TieAt(statusRows),
            latest?.EventId,
            heard.Length > 0);
    }

    private static long? TieAt(EventRow[] newestFirst)
    {
        var heard = newestFirst.Where(static row => row.EventType != BridgedEvent).ToArray();
        return heard is [var newest, ..]
            && heard
                .TakeWhile(row => row.Created == newest.Created && EventRank(row.EventType) == EventRank(newest.EventType))
                .Any(row => !SameFacts(row, newest))
                ? newest.Created
                : null;
    }

    private static bool SameFacts(EventRow row, EventRow other) =>
        row.Status == other.Status
        && row.PlanId == other.PlanId
        && row.CancelAtPeriodEnd == other.CancelAtPeriodEnd
        && row.PeriodEnd == other.PeriodEnd;

    private static EventRow? Latest(IEnumerable<EventRow> rows) =>
        rows
            .OrderByDescending(static row => row.Created)
            .ThenByDescending(static row => EventRank(row.EventType))
            .ThenByDescending(static row => row.EventId, StringComparer.Ordinal)
            .FirstOrDefault();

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
                IncludedPlan(account) is { Slug: not FreePlanSlug } plan ? plan : null,
                OptionalDate(account.Data, "current_period_end"),
                0,
                OptionalString(account.Data, "stripe_customer_id"))
            : null;

    private static bool BlocksCheckout(string status) =>
        status is ActiveStatus or TrialingStatus or PastDueStatus or UnpaidStatus or PausedStripeStatus or IncompleteStatus;

    private static bool IsTerminalStatus(string? status) =>
        status is CanceledStatus or IncompleteExpiredStripeStatus;
}
