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
    bool SharedCustomer = false,
    bool IsPlatformOwner = false);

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

    private sealed record AccountSources(
        StoredDocument? Account,
        CachedPlans Plans,
        IReadOnlyList<EventRow> Rows,
        IReadOnlySet<string>? Shared = null,
        bool Cacheable = true,
        IReadOnlySet<string>? Sole = null)
    {
        public bool SharedCustomer(string? customerId) => customerId is { } id && Shared is { } shared && shared.Contains(id);
    }

    private readonly union AccountSourcesOutcome(AccountSources, BillingStorageError);

    private readonly record struct Derived(SubscriptionState? Effective, SubscriptionState? Shown, IReadOnlyList<SubscriptionState> Granting, IReadOnlyList<SubscriptionState> All);

    private readonly record struct AccountView(AccountBilling Billing, PlanInfo ShownPlan);

    private readonly union AccountViewOutcome(AccountView, BillingStorageError);

    private enum MissingSubscription { Provision, Derive, NotFound }

    public ValueTask<AccountBillingOutcome> GetAccountBillingAsync(string userId, bool provision, CancellationToken cancellationToken)
    {
        if (systemStore.TryIsKnownPlatformOwner(userId))
        {
            return ValueTask.FromResult<AccountBillingOutcome>(PlatformOwnerAccountBilling(userId));
        }

        if (_cache.FindAccount(userId) is { } cached && cached.Subscription.Id.Length > 0 && IsFreshCachedAccount(cached))
        {
            return ValueTask.FromResult<AccountBillingOutcome>(cached);
        }

        return LoadAccountBillingAsync(userId, provision ? MissingSubscription.Provision : MissingSubscription.NotFound, cancellationToken);
    }

    public ValueTask<AccountBillingOutcome> ReadAccountBillingAsync(string userId, CancellationToken cancellationToken)
    {
        if (systemStore.TryIsKnownPlatformOwner(userId))
        {
            return ValueTask.FromResult<AccountBillingOutcome>(PlatformOwnerAccountBilling(userId));
        }

        if (_cache.FindAccount(userId) is { } cached && IsFreshCachedAccount(cached))
        {
            return ValueTask.FromResult<AccountBillingOutcome>(cached);
        }

        return LoadAccountBillingAsync(userId, MissingSubscription.Derive, cancellationToken);
    }

    private bool IsFreshCachedAccount(AccountBilling cached) =>
        !(PaymentProviderIds.IsPrepaidProvider(cached.Subscription.Provider)
            && cached.Subscription.CurrentPeriodEnd is { } expires
            && timeProvider.GetUtcNow() >= expires);

    private async ValueTask<AccountBillingOutcome> LoadAccountBillingAsync(string userId, MissingSubscription missing, CancellationToken cancellationToken)
    {
        if (await systemStore.IsVerifiedPlatformOwnerAsync(userId, cancellationToken))
        {
            return PlatformOwnerAccountBilling(userId);
        }

        var ticket = _cache.BeginAccountLoad(userId);
        try
        {
            var account = missing == MissingSubscription.Provision
                ? await EnsureSubscriptionDocAsync(userId, cancellationToken)
                : await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
            return account switch
            {
                StoredDocument doc => await ToAccountBillingAsync(userId, doc, ticket, cancellationToken),
                BillingNotFound when missing == MissingSubscription.Derive => await ToAccountBillingAsync(userId, null, ticket, cancellationToken),
                BillingNotFound nf => nf,
                BillingStorageError s => s,
            };
        }
        finally
        {
            _cache.EndAccountLoad(ticket);
        }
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

    private ValueTask<AccountBillingOutcome> ResolveCustomerAccessAsync(
        AccountBilling account,
        AccountSources sources,
        CancellationToken cancellationToken)
    {
        if (account.Subscription is not { StripeCustomerId: { Length: > 0 } customerId } info)
        {
            return ValueTask.FromResult<AccountBillingOutcome>(account);
        }

        if (sources.Shared is { } shared && shared.Contains(customerId))
        {
            return ValueTask.FromResult<AccountBillingOutcome>(
                account with { Subscription = info with { StripeCustomerId = null }, SharedCustomer = true });
        }

        if (sources.Sole is { } sole && sole.Contains(customerId))
        {
            return ValueTask.FromResult<AccountBillingOutcome>(account);
        }

        return CustomerAccessAsync(account, cancellationToken);
    }

    private async ValueTask<AccountBillingOutcome> ToAccountBillingAsync(
        string userId,
        StoredDocument? account,
        BillingStorageCache.AccountLoadTicket ticket,
        CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        if (sources is BillingStorageError sourceError)
        {
            return sourceError;
        }

        var found = sources switch
        {
            AccountSources s => s,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var viewed = View(userId, found, Derive(userId, found, null, timeProvider.GetUtcNow()));
        if (viewed is BillingStorageError viewError)
        {
            return viewError;
        }

        var ready = viewed switch
        {
            AccountView v => v,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (account is { } doc && ProjectionDiffers(doc, ready))
        {
            return await ReprojectAsync(userId, ready.Billing, cancellationToken);
        }

        var preStrippedCustomerId = ready.Billing.Subscription.StripeCustomerId;
        var resolvedOutcome = await ResolveCustomerAccessAsync(ready.Billing, found, cancellationToken);
        if (resolvedOutcome is AccountBilling resolved && found.Cacheable)
        {
            CollectAccountKeys(found, preStrippedCustomerId, resolved, out var customerIds, out var subscriptionIds);
            return _cache.RememberAccount(ticket, resolved, customerIds, subscriptionIds);
        }

        return resolvedOutcome;
    }

    private static void CollectAccountKeys(
        AccountSources sources,
        string? preStrippedCustomerId,
        AccountBilling billing,
        out HashSet<string>? customerIds,
        out HashSet<string>? subscriptionIds)
    {
        customerIds = null;
        subscriptionIds = null;

        if (preStrippedCustomerId is { Length: > 0 })
        {
            (customerIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(preStrippedCustomerId);
        }

        if (billing.Subscription.StripeCustomerId is { Length: > 0 } billingCustomer)
        {
            (customerIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(billingCustomer);
        }

        if (billing.Subscription.StripeSubscriptionId is { Length: > 0 } billingSub)
        {
            (subscriptionIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(billingSub);
        }

        if (sources.Account is { } doc)
        {
            if (OptionalString(doc.Data, "stripe_customer_id") is { Length: > 0 } docCustomer)
            {
                (customerIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(docCustomer);
            }

            if (OptionalString(doc.Data, "stripe_subscription_id") is { Length: > 0 } docSub)
            {
                (subscriptionIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(docSub);
            }
        }

        var rows = sources.Rows;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.CustomerId is { Length: > 0 } rowCustomer)
            {
                (customerIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(rowCustomer);
            }

            if (row.SubscriptionId is { Length: > 0 } rowSub)
            {
                (subscriptionIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(rowSub);
            }
        }

        var live = billing.LiveSubscriptions;
        for (var i = 0; i < live.Count; i++)
        {
            var item = live[i];
            if (item.CustomerId is { Length: > 0 } liveCustomer)
            {
                (customerIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(liveCustomer);
            }

            if (item.SubscriptionId.Length > 0)
            {
                (subscriptionIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(item.SubscriptionId);
            }
        }
    }

    private async ValueTask<AccountBillingOutcome> ReprojectAsync(string userId, AccountBilling seen, CancellationToken cancellationToken)
    {
        await using var lease = await _accountGates.AcquireAsync(userId, cancellationToken);
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await ReprojectDocumentAsync(userId, doc, seen, cancellationToken),
            BillingNotFound => await CustomerAccessAsync(seen, cancellationToken),
            BillingStorageError s => await CustomerAccessAsync(Unprojected(userId, null, s.Message, seen), cancellationToken),
        };
    }

    private async ValueTask<AccountBillingOutcome> ReprojectDocumentAsync(
        string userId,
        StoredDocument account,
        AccountBilling seen,
        CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        if (sources is BillingStorageError sourceError)
        {
            return await CustomerAccessAsync(Unprojected(userId, null, sourceError.Message, seen), cancellationToken);
        }

        var found = sources switch
        {
            AccountSources s => s,
            BillingStorageError => throw new InvalidOperationException(),
        };
        var view = View(userId, found, Derive(userId, found, null, timeProvider.GetUtcNow()));
        return view switch
        {
            AccountView fresh => await ResolveCustomerAccessAsync(
                await WriteProjectionAsync(account, fresh, null, cancellationToken) is { } reason
                    ? Unprojected(userId, null, reason, fresh.Billing)
                    : fresh.Billing,
                found,
                cancellationToken),
            BillingStorageError s => await CustomerAccessAsync(Unprojected(userId, null, s.Message, seen), cancellationToken),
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

        return sources.Plans.FreePlan switch
        {
            { } free when derived.Shown is { } pending && MapStripeStatus(pending.Status) == IncompleteStatus =>
                new AccountView(Describe(userId, sources, derived, Pending(userId, sources.Account, pending, free), free), free),
            { } free when derived.Shown is { Plan: { } shownPlan } shown =>
                new AccountView(Describe(userId, sources, derived, Show(userId, sources.Account, shown, shownPlan, free.Limits), free), shownPlan),
            { } free => new AccountView(Describe(userId, sources, derived, FreeInfo(userId, sources.Account, free), free), free),
            null => new BillingStorageError("Default free plan is missing."),
        };
    }

    private static AccountBilling Describe(string userId, AccountSources sources, Derived derived, SubscriptionInfo shown, PlanInfo effective)
    {
        var blocksCheckout = false;
        List<LiveSubscription>? live = null;
        var accountCustomer = AccountCustomer(sources.Account);
        var all = derived.All;
        for (var i = 0; i < all.Count; i++)
        {
            var state = all[i];
            if (!blocksCheckout && (state.Plan is not null || state.Status is not null) && BlocksCheckout(MapStripeStatus(state.Status)))
            {
                blocksCheckout = true;
            }

            if (!IsTerminalStatus(state.Status))
            {
                (live ??= new List<LiveSubscription>(all.Count)).Add(new LiveSubscription(state.SubscriptionId, state.CustomerId ?? accountCustomer));
            }
        }

        return new AccountBilling(
            shown with { StripeCustomerId = EffectiveCustomerOf(sources, derived, shown), UserId = userId },
            effective,
            blocksCheckout,
            live is null ? [] : live,
            SharedCustomer: sources.Shared is { Count: > 0 });
    }

    private static string? EffectiveCustomerOf(AccountSources sources, Derived derived, SubscriptionInfo shown) =>
        derived.Effective is { CustomerId: { Length: > 0 } effectiveCustomer }
            ? effectiveCustomer
            : shown.StripeCustomerId is { Length: > 0 } shownCustomer
                ? shownCustomer
                : CustomerOf(sources, derived.All);

    private static SubscriptionInfo Show(string userId, StoredDocument? account, SubscriptionState state, PlanInfo plan, PlanLimits? effectiveLimits = null) =>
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
            effectiveLimits ?? plan.Limits)
        {
            StorageBreaks = state.StorageBreaks ?? [],
        };

    private static SubscriptionInfo Pending(string userId, StoredDocument? account, SubscriptionState state, PlanInfo free) =>
        new(account?.Id ?? string.Empty, userId, free.Slug, free.Name, IncompleteStatus, state.CustomerId, state.SubscriptionId, null, false, free.Limits);

    private static SubscriptionInfo FreeInfo(string userId, StoredDocument? account, PlanInfo free) =>
        new(account?.Id ?? string.Empty, userId, free.Slug, free.Name, ActiveStatus, null, null, null, false, free.Limits);

    private static string? AccountCustomer(StoredDocument? account) =>
        account is { } doc ? OptionalString(doc.Data, "stripe_customer_id") : null;

    private static string? CustomerOf(AccountSources sources, IReadOnlyList<SubscriptionState> states)
    {
        if (AccountCustomer(sources.Account) is { } customer)
        {
            return customer;
        }

        for (var i = 0; i < states.Count; i++)
        {
            if (states[i].CustomerId is { } id && !sources.SharedCustomer(id))
            {
                return id;
            }
        }

        return null;
    }

    private async ValueTask<AccountSourcesOutcome> ReadAccountSourcesAsync(string userId, StoredDocument? account, CancellationToken cancellationToken)
    {
        var plans = await LoadCachedPlansAsync(cancellationToken);
        return plans switch
        {
            CachedPlans known => await ReadOwnedRowsAsync(userId, account, known, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountSourcesOutcome> ReadOwnedRowsAsync(
        string userId,
        StoredDocument? account,
        CachedPlans plans,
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
        CachedPlans plans,
        IReadOnlyList<StoredDocument> direct,
        CancellationToken cancellationToken)
    {
        var rows = new List<EventRow>(direct.Count);
        AppendRows(rows, direct);
        if (AccountCustomer(account) is not { } customer)
        {
            return await ReadForeignRowsAsync(userId, account, plans, rows, cancellationToken);
        }

        var remaining = new FilterNode(FilterOperator.And, Children:
        [
            Eq(RowCustomerField, customer),
            Neq(RowUserField, userId),
        ]);
        var byCustomer = await ReadEventDocumentsAsync(remaining, cancellationToken);
        if (byCustomer is IReadOnlyList<StoredDocument> docs)
        {
            AppendRows(rows, docs);
            return await ReadForeignRowsAsync(userId, account, plans, rows, cancellationToken);
        }

        return byCustomer switch
        {
            BillingStorageError s => s,
            IReadOnlyList<StoredDocument> => throw new InvalidOperationException(),
        };
    }

    private static void AppendRows(List<EventRow> target, IReadOnlyList<StoredDocument> docs)
    {
        for (var i = 0; i < docs.Count; i++)
        {
            if (RowFromDocument(docs[i]) is { } row)
            {
                target.Add(row);
            }
        }
    }

    private async ValueTask<AccountSourcesOutcome> ReadForeignRowsAsync(
        string userId,
        StoredDocument? account,
        CachedPlans plans,
        List<EventRow> rows,
        CancellationToken cancellationToken)
    {
        var customer = AccountCustomer(account);
        HashSet<string>? foreign = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SubscriptionId is { } subId && row.CustomerId != customer)
            {
                (foreign ??= new HashSet<string>(StringComparer.Ordinal)).Add(subId);
            }
        }

        if (foreign is null || foreign.Count == 0)
        {
            return await ReadUnextractedRowsAsync(userId, account, plans, rows, cancellationToken);
        }

        if (foreign.Count > MaxInValues && FirstLimitHit($"foreign:{userId}"))
        {
            LogForeignLimit(logger, userId, foreign.Count, MaxInValues);
        }

        var values = BuildElement(writer =>
        {
            writer.WriteStartArray();
            var taken = 0;
            foreach (var subscriptionId in foreign)
            {
                if (taken++ >= MaxInValues)
                {
                    break;
                }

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
        if (more is IReadOnlyList<StoredDocument> docs)
        {
            AppendRows(rows, docs);
            return await ReadUnextractedRowsAsync(userId, account, plans, rows, cancellationToken);
        }

        return more switch
        {
            BillingStorageError s => s,
            IReadOnlyList<StoredDocument> => throw new InvalidOperationException(),
        };
    }

    private async ValueTask<AccountSourcesOutcome> ReadUnextractedRowsAsync(
        string userId,
        StoredDocument? account,
        CachedPlans plans,
        List<EventRow> rows,
        CancellationToken cancellationToken)
    {
        if (_cache.HasVerifiedNoUnextracted)
        {
            return await SharedThenBridgedAsync(userId, new AccountSources(account, plans, rows), cancellationToken);
        }

        var unextractedEpoch = _cache.CaptureUnextractedEpoch();
        var res = await engine.QueryAsync(
            Db,
            BillingEventsCol,
            new QueryRequest(Where: Unextracted(), Sort: SortByIdDesc, Limit: ScanPageSize, IncludeTotal: false),
            cancellationToken);
        if (res is QueryResponse { Items.Count: 0 })
        {
            _cache.MarkNoUnextracted(unextractedEpoch);
            return await SharedThenBridgedAsync(userId, new AccountSources(account, plans, rows), cancellationToken);
        }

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
}
