using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing.Providers;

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
        bool StripeKnown = false,
        long[]? StorageBreaks = null);

    private sealed record AccountSources(StoredDocument? Account, IReadOnlyList<PlanInfo> Plans, IReadOnlyList<EventRow> Rows, IReadOnlySet<string>? Shared = null, bool Cacheable = true)
    {
        public bool SharedCustomer(string? customerId) => customerId is { } id && Shared is { } shared && shared.Contains(id);
    }

    private readonly union AccountSourcesOutcome(AccountSources, BillingStorageError);

    private readonly record struct Derived(SubscriptionState? Effective, SubscriptionState? Shown, IReadOnlyList<SubscriptionState> Granting, IReadOnlyList<SubscriptionState> All);

    private readonly record struct AccountView(AccountBilling Billing, PlanInfo ShownPlan);

    private readonly union AccountViewOutcome(AccountView, BillingStorageError);

    private enum MissingSubscription { Provision, Derive, NotFound }

    public async ValueTask<AccountBillingOutcome> GetAccountBillingAsync(string userId, bool provision, CancellationToken cancellationToken) =>
        await CustomerAccessAsync(
            await LoadAccountBillingAsync(userId, provision ? MissingSubscription.Provision : MissingSubscription.NotFound, cancellationToken),
            cancellationToken);

    public ValueTask<AccountBillingOutcome> ReadAccountBillingAsync(string userId, CancellationToken cancellationToken) =>
        LoadAccountBillingAsync(userId, MissingSubscription.Derive, cancellationToken);

    private async ValueTask<AccountBillingOutcome> LoadAccountBillingAsync(string userId, MissingSubscription missing, CancellationToken cancellationToken)
    {
        if (_cache.FindAccount(userId, out var epoch) is { } cached
            && (cached.Subscription.Id.Length > 0 || missing == MissingSubscription.Derive))
        {
            return cached;
        }

        var account = missing == MissingSubscription.Provision
            ? await EnsureSubscriptionDocAsync(userId, cancellationToken)
            : await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await ToAccountBillingAsync(userId, doc, epoch, cancellationToken),
            BillingNotFound when missing == MissingSubscription.Derive => await ToAccountBillingAsync(userId, null, epoch, cancellationToken),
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

    private async ValueTask<AccountBillingOutcome> ToAccountBillingAsync(string userId, StoredDocument? account, long epoch, CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        return sources switch
        {
            AccountSources found => View(userId, found, Derive(userId, found, null, timeProvider.GetUtcNow())) switch
            {
                AccountView ready when account is { } doc && ProjectionDiffers(doc, ready) => await ReprojectAsync(userId, ready.Billing, cancellationToken),
                AccountView ready when found.Cacheable => _cache.RememberAccount(ready.Billing, epoch),
                AccountView ready => ready.Billing,
                BillingStorageError s => s,
            },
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
            AccountSources found => View(userId, found, Derive(userId, found, null, timeProvider.GetUtcNow())),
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
            shown with { StripeCustomerId = shown.StripeCustomerId ?? CustomerOf(sources, derived.All), UserId = userId },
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
            plan.Limits)
        {
            StorageBreaks = state.StorageBreaks ?? [],
        };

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
        var direct = await ReadEventDocumentsAsync(Eq(RowUserField, userId), cancellationToken);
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

        var remaining = new FilterNode(FilterOperator.And, Children:
        [
            Eq(RowCustomerField, customer),
            Neq(RowUserField, userId),
        ]);
        var byCustomer = await ReadEventDocumentsAsync(remaining, cancellationToken);
        return byCustomer switch
        {
            IReadOnlyList<StoredDocument> docs => await ReadForeignRowsAsync(
                userId,
                account,
                plans,
                [.. direct.Concat(docs).Select(RowFromDocument).OfType<EventRow>()],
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
        var remaining = new FilterNode(FilterOperator.And, Children:
        [
            new FilterNode(FilterOperator.In, RowSubscriptionField, values),
            Neq(RowUserField, userId),
            .. customer is null ? Array.Empty<FilterNode>() : [Neq(RowCustomerField, customer)],
        ]);
        var more = await ReadEventDocumentsAsync(remaining, cancellationToken);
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
            new QueryRequest(Where: Unextracted(), Sort: [new SortSpec("id", SortDirection.Desc)], Limit: ScanPageSize, IncludeTotal: false),
            cancellationToken);
        if (res is QueryResponse { Items.Count: ScanPageSize } && FirstLimitHit($"unextracted:{userId}"))
        {
            LogUnextractedLimit(logger, userId, ScanPageSize);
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

    private ValueTask<DocumentsOutcome> ReadEventDocumentsAsync(FilterNode filter, CancellationToken cancellationToken) =>
        ListAllDocsAsync(BillingEventsCol, filter, RowFields, cancellationToken);

    private static Derived Derive(string userId, AccountSources sources, string? excludedEventId, DateTimeOffset now)
    {
        var customer = AccountCustomer(sources.Account);
        var plans = PlansById(sources.Plans);
        var ordered = sources.Rows
            .Where(row => row.SubscriptionId is not null && row.EventId != excludedEventId)
            .GroupBy(static row => row.SubscriptionId!, StringComparer.Ordinal)
            .Where(group => Belongs(group, userId, customer, sources))
            .Select(group => FromRows(group.Key, group, plans, now))
            .OrderBy(static state => state.Created)
            .ThenBy(static state => state.SubscriptionId, StringComparer.Ordinal)
            .ToArray();
        var granting = ordered.Where(static state => state.Plan is not null && GrantsPaidPlan(MapStripeStatus(state.Status))).ToArray();
        var effective = granting.FirstOrDefault()
            ?? ordered.FirstOrDefault(static state => state.Plan is not null && state.Status == PastDueStatus);
        var shown = effective
            ?? ordered.FirstOrDefault(static state => state.Plan is not null && BlocksCheckout(MapStripeStatus(state.Status)) && MapStripeStatus(state.Status) != IncompleteStatus)
            ?? ordered.FirstOrDefault(static state => state.Plan is not null && MapStripeStatus(state.Status) == IncompleteStatus);
        return new Derived(effective, shown, granting, ordered);
    }

    private static Dictionary<string, PlanInfo> PlansById(IReadOnlyList<PlanInfo> plans) =>
        plans.ToDictionary(static plan => plan.Id, StringComparer.Ordinal);

    private static bool Belongs(IEnumerable<EventRow> rows, string userId, string? customer, AccountSources sources) =>
        rows.Any(row => row.UserId == userId)
        || (customer is not null && !sources.SharedCustomer(customer) && rows.All(static row => row.UserId is null) && rows.Any(row => row.CustomerId == customer));

    private static SubscriptionState FromRows(string subscriptionId, IEnumerable<EventRow> rows, Dictionary<string, PlanInfo> plans, DateTimeOffset now)
    {
        var final = rows.Any(static row => IsTerminalStatus(row.Status));
        var latest = Latest(rows.Where(static row => IsStatusRow(row.EventType)));
        var planned = Latest(rows.Where(row => row.PlanId is { } planId && plans.ContainsKey(planId)));
        var period = latest?.PeriodEnd is not null
            ? latest
            : Latest(rows.Where(static row => IsStatusRow(row.EventType) && row.PeriodEnd is not null));
        var periodEnd = rows
            .Where(row => period is null || row == period || row.Created > period.Created)
            .Max(static row => row.PeriodEnd);
        var prepaidExpired = PaymentProviderIds.IsPrepaidProvider(PaymentProviderIds.ProviderOfSubscription(subscriptionId))
            && periodEnd is { } expires && now >= expires;
        final = final || prepaidExpired;
        var heard = rows.Where(static row => row.EventType != BridgedEvent).ToArray();
        var created = heard.Min(static row => row.SubscriptionCreated ?? (long?)row.Created);
        var checkoutCanActivate = latest is null or { EventType: BridgedEvent, Status: IncompleteStatus, PlanId: null };
        var status = final
            ? CanceledStatus
            : checkoutCanActivate && rows.Any(static row => row.CheckoutPaid) ? ActiveStatus : latest?.Status;
        return new SubscriptionState(
            subscriptionId,
            status,
            !final && latest?.CancelAtPeriodEnd == true,
            planned is { PlanId: { } resolved } ? plans[resolved] : null,
            periodEnd,
            created ?? 0,
            rows.Select(static row => row.CustomerId).FirstOrDefault(static id => id is not null),
            heard.Max(static row => (long?)row.Created) ?? 0,
            TieAt(heard, latest),
            latest?.EventId,
            created.HasValue,
            [.. rows.Where(row => EndsStorageGrant(row, plans)).Select(static row => row.Created)]);
    }

    private static bool EndsStorageGrant(EventRow row, Dictionary<string, PlanInfo> plans) =>
        (row.PlanId is { } planId && plans.TryGetValue(planId, out var plan) && plan.Slug != "pro")
        || (IsStatusRow(row.EventType) && row.Status is { } status
            && MapStripeStatus(status) is UnpaidStatus or PausedStripeStatus or CanceledStatus);

    private static long? TieAt(IEnumerable<EventRow> heard, EventRow? latest)
    {
        var newest = latest?.EventType == BridgedEvent ? Latest(heard.Where(static row => IsStatusRow(row.EventType))) : latest;
        return newest is not null
            && heard.Any(row => row.Created == newest.Created && IsStatusRow(row.EventType)
                && EventRank(row.EventType) == EventRank(newest.EventType) && !SameFacts(row, newest))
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
            .OrderByDescending(static row => IsSubscriptionEvent(row.EventType))
            .ThenByDescending(static row => row.Created)
            .ThenByDescending(static row => EventRank(row.EventType))
            .ThenBy(static row => IsReconcileRow(row))
            .ThenByDescending(static row => GrantsPaidPlan(MapStripeStatus(row.Status)))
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
