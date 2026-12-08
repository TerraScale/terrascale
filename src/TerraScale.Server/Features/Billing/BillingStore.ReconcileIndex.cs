using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private const int ScanPageSize = 1000;
    private const int ChangeReadBatch = 200;
    private const int MaxTrackedChanges = 10_000;

    private static readonly string[] AccountScanFields =
        ["user_id", "stripe_subscription_id", "stripe_customer_id", "status", "current_period_end", "cancel_at_period_end"];

    private static readonly string[] SubscriptionField = [RowSubscriptionField];

    private static readonly Dictionary<string, PlanInfo> NoPlans = new(StringComparer.Ordinal);

    private readonly Lock _reconcileChangeLock = new();
    private HashSet<string> _changedEventDocs = new(StringComparer.Ordinal);
    private HashSet<string> _changedAccountDocs = new(StringComparer.Ordinal);
    private long _rescanRequests = 1;
    private long _rescannedAt;

    private readonly Dictionary<string, ReconcileWatch> _reconcileWatch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WatchedAccount> _watchedAccounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _customerOwners = new(StringComparer.Ordinal);

    private sealed record ReconcileWatch(string SubscriptionId, string? UserId, string? CustomerId, DateTimeOffset DueAt, long? TieAt, bool DocumentOnly);

    private sealed record WatchedAccount(string UserId, string? CustomerId, string? DocumentOnlySubscription);

    private sealed record ReconcileChanges(long Generation, bool Rescan, IReadOnlyCollection<string> EventDocs, IReadOnlyCollection<string> AccountDocs);

    private readonly record struct IndexReady;

    private readonly union IndexOutcome(IndexReady, BillingStorageError);

    private readonly record struct ScanMore(string? After);

    private readonly record struct ScanFinished;

    private readonly union ScanProgress(ScanMore, ScanFinished, BillingStorageError);

    private readonly record struct ScanStep(string? After, IndexOutcome? Done);

    private readonly union RowsOutcome(IReadOnlyList<EventRow>, BillingStorageError);

    private readonly union HasRowsOutcome(bool, BillingStorageError);

    private sealed class ListenerSet(IDisposable[] listeners) : IDisposable
    {
        public void Dispose()
        {
            foreach (var listener in listeners)
            {
                listener.Dispose();
            }
        }
    }

    public IDisposable TrackReconcileChanges() =>
        new ListenerSet(
        [
            engine.AddLocalCommitListener(OnBillingCommitted),
            engine.AddRemoteApplyListener(OnBillingCommitted),
            engine.AddDatabaseRestoredListener(OnBillingRestored),
        ]);

    private void OnBillingCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        lock (_reconcileChangeLock)
        {
            foreach (var entry in batch.Entries)
            {
                Track(entry, batch.SeqsChangingOtherRows.Contains(entry.Seq));
            }
        }
    }

    private void Track(OpLogEntry entry, bool changesOtherRows)
    {
        var events = entry.Collection == BillingEventsCol;
        if (!changesOtherRows && !events && entry.Collection != SubscriptionsCol)
        {
            return;
        }

        var changed = events ? _changedEventDocs : _changedAccountDocs;
        if (changesOtherRows || entry.DocId is not { } docId || (events && entry.Kind == OpLogKinds.DocumentDelete) || changed.Count >= MaxTrackedChanges)
        {
            _rescanRequests++;
            return;
        }

        changed.Add(docId);
    }

    private void OnBillingRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
        {
            RequestRescan();
        }
    }

    private void RequestRescan()
    {
        lock (_reconcileChangeLock)
        {
            _rescanRequests++;
        }
    }

    private ReconcileChanges TakeReconcileChanges()
    {
        lock (_reconcileChangeLock)
        {
            var taken = new ReconcileChanges(_rescanRequests, _rescanRequests != _rescannedAt, _changedEventDocs, _changedAccountDocs);
            _changedEventDocs = new(StringComparer.Ordinal);
            _changedAccountDocs = new(StringComparer.Ordinal);
            return taken;
        }
    }

    private void MarkRescanned(long generation)
    {
        lock (_reconcileChangeLock)
        {
            _rescannedAt = generation;
        }
    }

    public async ValueTask<ReconcileOwnersOutcome> FindReconcileOwnersAsync(CancellationToken cancellationToken)
    {
        var changes = TakeReconcileChanges();
        try
        {
            var indexed = changes.Rescan ? await RescanAsync(cancellationToken) : await RefreshAsync(changes, cancellationToken);
            return indexed switch
            {
                IndexReady => Indexed(changes),
                BillingStorageError s => Unindexed(s),
            };
        }
        catch (Exception)
        {
            RequestRescan();
            throw;
        }
    }

    private List<ReconcileOwner> Indexed(ReconcileChanges changes)
    {
        if (changes.Rescan)
        {
            MarkRescanned(changes.Generation);
        }

        return DueOwners(timeProvider.GetUtcNow());
    }

    private BillingStorageError Unindexed(BillingStorageError failure)
    {
        RequestRescan();
        return failure;
    }

    private List<ReconcileOwner> DueOwners(DateTimeOffset now) =>
    [
        .. _reconcileWatch.Values
            .Where(watch => watch.DueAt < now)
            .Select(watch => (Owner: watch.UserId ?? (watch.CustomerId is { } customer && _customerOwners.TryGetValue(customer, out var user) ? user : null), Watch: watch))
            .Where(static item => item.Owner is not null)
            .GroupBy(static item => item.Owner!, StringComparer.Ordinal)
            .OrderBy(static owner => owner.Key, StringComparer.Ordinal)
            .Select(static owner => new ReconcileOwner(
                owner.Key,
                null,
                [.. owner.Select(static item => new ReconcileTarget(item.Watch.SubscriptionId, item.Watch.CustomerId, item.Watch.TieAt))])),
    ];

    private async ValueTask<IndexOutcome> RescanAsync(CancellationToken cancellationToken)
    {
        _reconcileWatch.Clear();
        _watchedAccounts.Clear();
        _customerOwners.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = await ScanAllAsync(after => ScanRowsPageAsync(after, seen, cancellationToken));
        return rows switch
        {
            IndexReady => await ScanAllAsync(after => ScanAccountsPageAsync(after, seen, cancellationToken)),
            BillingStorageError failed => failed,
        };
    }

    private static async ValueTask<IndexOutcome> ScanAllAsync(Func<string?, ValueTask<ScanProgress>> scanPage)
    {
        var step = new ScanStep(null, null);
        while (true)
        {
            step = await scanPage(step.After) switch
            {
                ScanMore more => new ScanStep(more.After, null),
                ScanFinished => new ScanStep(null, new IndexReady()),
                BillingStorageError failed => new ScanStep(null, failed),
            };
            if (step.Done is { } done)
            {
                return done;
            }
        }
    }

    private async ValueTask<ScanProgress> ScanRowsPageAsync(string? after, HashSet<string> seen, CancellationToken cancellationToken)
    {
        var page = await QueryPageAsync(
            BillingEventsCol,
            after is { } cursor ? Gt(RowSubscriptionField, cursor) : NotNull(RowSubscriptionField),
            [new SortSpec(RowSubscriptionField), new SortSpec("id")],
            RowFields,
            cancellationToken);
        return page switch
        {
            IReadOnlyList<StoredDocument> items when items.Count < ScanPageSize => WatchPage(items, seen, new ScanFinished()),
            IReadOnlyList<StoredDocument> items => await WatchCutPageAsync(items, seen, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ScanProgress> WatchCutPageAsync(IReadOnlyList<StoredDocument> items, HashSet<string> seen, CancellationToken cancellationToken)
    {
        var last = OptionalString(items[^1].Data, RowSubscriptionField) ?? string.Empty;
        WatchPage([.. items.Where(doc => OptionalString(doc.Data, RowSubscriptionField) != last)], seen, new ScanFinished());
        var rows = await ReadSubscriptionRowsAsync(last, cancellationToken);
        return rows switch
        {
            IReadOnlyList<EventRow> found => WatchGroup(last, found, seen, new ScanMore(last)),
            BillingStorageError s => s,
        };
    }

    private ScanProgress WatchPage(IReadOnlyList<StoredDocument> items, HashSet<string> seen, ScanProgress next)
    {
        foreach (var group in items.Select(RowFromDocument).OfType<EventRow>().GroupBy(static row => row.SubscriptionId ?? string.Empty, StringComparer.Ordinal))
        {
            WatchGroup(group.Key, [.. group], seen, next);
        }

        return next;
    }

    private ScanProgress WatchGroup(string subscriptionId, IReadOnlyList<EventRow> rows, HashSet<string> seen, ScanProgress next)
    {
        seen.Add(subscriptionId);
        WatchRows(subscriptionId, rows);
        return next;
    }

    private void WatchRows(string subscriptionId, IReadOnlyList<EventRow> rows)
    {
        var state = FromRows(subscriptionId, rows, NoPlans);
        if (rows.Count > 0 && DueAt(state) is { } dueAt)
        {
            _reconcileWatch[subscriptionId] = new ReconcileWatch(
                subscriptionId,
                rows.Select(static row => row.UserId).FirstOrDefault(static id => id is not null),
                state.CustomerId,
                dueAt,
                state.TieAt,
                false);
        }
        else if (rows.Count > 0 || _reconcileWatch.GetValueOrDefault(subscriptionId) is { DocumentOnly: false })
        {
            _reconcileWatch.Remove(subscriptionId);
        }
    }

    private async ValueTask<ScanProgress> ScanAccountsPageAsync(string? after, HashSet<string> seen, CancellationToken cancellationToken)
    {
        var linked = new FilterNode(FilterOperator.Or, Children: [NotNull("stripe_subscription_id"), NotNull("stripe_customer_id")]);
        var page = await QueryPageAsync(
            SubscriptionsCol,
            after is { } cursor ? new FilterNode(FilterOperator.And, Children: [linked, Gt("id", cursor)]) : linked,
            [new SortSpec("id")],
            AccountScanFields,
            cancellationToken);
        return page switch
        {
            IReadOnlyList<StoredDocument> items => WatchAccounts(items, seen, items.Count < ScanPageSize ? new ScanFinished() : new ScanMore(items[^1].Id)),
            BillingStorageError s => s,
        };
    }

    private ScanProgress WatchAccounts(IReadOnlyList<StoredDocument> items, HashSet<string> seen, ScanProgress next)
    {
        foreach (var account in items)
        {
            WatchAccount(account.Id, account, DocumentState(account) is { } legacy && seen.Contains(legacy.SubscriptionId));
        }

        return next;
    }

    private void WatchAccount(string docId, StoredDocument? account, bool subscriptionHasRows)
    {
        if (_watchedAccounts.Remove(docId, out var previous))
        {
            Unwatch(previous);
        }

        if (account is null || OptionalString(account.Data, "user_id") is not { } userId)
        {
            return;
        }

        var customer = OptionalString(account.Data, "stripe_customer_id");
        var documentOnly = DocumentState(account) is { } legacy && !subscriptionHasRows && DueAt(legacy) is not null ? legacy : null;
        if (customer is null && documentOnly is null)
        {
            return;
        }

        _watchedAccounts[docId] = new WatchedAccount(userId, customer, documentOnly?.SubscriptionId);
        if (customer is { } id)
        {
            _customerOwners.TryAdd(id, userId);
        }

        if (documentOnly is { } named)
        {
            _reconcileWatch[named.SubscriptionId] = new ReconcileWatch(named.SubscriptionId, userId, named.CustomerId, DateTimeOffset.MinValue, null, true);
        }
    }

    private void Unwatch(WatchedAccount previous)
    {
        if (previous.CustomerId is { } customer && _customerOwners.GetValueOrDefault(customer) == previous.UserId)
        {
            _customerOwners.Remove(customer);
        }

        if (previous.DocumentOnlySubscription is { } subscriptionId && _reconcileWatch.GetValueOrDefault(subscriptionId) is { DocumentOnly: true })
        {
            _reconcileWatch.Remove(subscriptionId);
        }
    }

    private async ValueTask<IndexOutcome> RefreshAsync(ReconcileChanges changes, CancellationToken cancellationToken)
    {
        var subscriptions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in changes.EventDocs.Chunk(ChangeReadBatch))
        {
            if (await CollectSubscriptionsAsync(chunk, subscriptions, cancellationToken) is BillingStorageError failed)
            {
                return failed;
            }
        }

        foreach (var subscriptionId in subscriptions)
        {
            if (await RefreshSubscriptionAsync(subscriptionId, cancellationToken) is BillingStorageError failed)
            {
                return failed;
            }
        }

        foreach (var chunk in changes.AccountDocs.Chunk(ChangeReadBatch))
        {
            if (await RefreshAccountsAsync(chunk, cancellationToken) is BillingStorageError failed)
            {
                return failed;
            }
        }

        return new IndexReady();
    }

    private async ValueTask<IndexOutcome> CollectSubscriptionsAsync(string[] eventDocs, HashSet<string> subscriptions, CancellationToken cancellationToken)
    {
        var page = await QueryPageAsync(BillingEventsCol, InIds(eventDocs), [new SortSpec("id")], SubscriptionField, cancellationToken);
        return page switch
        {
            IReadOnlyList<StoredDocument> items => Collected(items, subscriptions),
            BillingStorageError s => s,
        };
    }

    private static IndexReady Collected(IReadOnlyList<StoredDocument> items, HashSet<string> subscriptions)
    {
        subscriptions.UnionWith(items.Select(static doc => OptionalString(doc.Data, RowSubscriptionField)).OfType<string>());
        return new IndexReady();
    }

    private async ValueTask<IndexOutcome> RefreshSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        var rows = await ReadSubscriptionRowsAsync(subscriptionId, cancellationToken);
        return rows switch
        {
            IReadOnlyList<EventRow> found => Refreshed(subscriptionId, found),
            BillingStorageError s => s,
        };
    }

    private IndexReady Refreshed(string subscriptionId, IReadOnlyList<EventRow> rows)
    {
        WatchRows(subscriptionId, rows);
        return new IndexReady();
    }

    private async ValueTask<IndexOutcome> RefreshAccountsAsync(string[] docIds, CancellationToken cancellationToken)
    {
        var page = await QueryPageAsync(SubscriptionsCol, InIds(docIds), [new SortSpec("id")], AccountScanFields, cancellationToken);
        return page switch
        {
            IReadOnlyList<StoredDocument> items => await RefreshAccountsAsync(docIds, items.ToDictionary(static doc => doc.Id, StringComparer.Ordinal), cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<IndexOutcome> RefreshAccountsAsync(string[] docIds, Dictionary<string, StoredDocument> found, CancellationToken cancellationToken)
    {
        foreach (var docId in docIds)
        {
            if (await RefreshAccountAsync(docId, found.GetValueOrDefault(docId), cancellationToken) is BillingStorageError failed)
            {
                return failed;
            }
        }

        return new IndexReady();
    }

    private async ValueTask<IndexOutcome> RefreshAccountAsync(string docId, StoredDocument? account, CancellationToken cancellationToken)
    {
        if (account is null || DocumentState(account) is not { } legacy || DueAt(legacy) is null)
        {
            WatchAccount(docId, account, false);
            return new IndexReady();
        }

        var hasRows = await HasRowsAsync(legacy.SubscriptionId, cancellationToken);
        return hasRows switch
        {
            bool known => WatchedAccountReady(docId, account, known),
            BillingStorageError s => s,
        };
    }

    private IndexReady WatchedAccountReady(string docId, StoredDocument account, bool subscriptionHasRows)
    {
        WatchAccount(docId, account, subscriptionHasRows);
        return new IndexReady();
    }

    private async ValueTask<HasRowsOutcome> HasRowsAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            BillingEventsCol,
            new QueryRequest(Where: Eq(RowSubscriptionField, subscriptionId), Select: SubscriptionField, Limit: 1, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => r.Items.Count > 0,
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<RowsOutcome> ReadSubscriptionRowsAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        var docs = await ReadEventDocumentsAsync(Eq(RowSubscriptionField, subscriptionId), null, [], cancellationToken);
        return docs switch
        {
            IReadOnlyList<StoredDocument> items => items.Select(RowFromDocument).OfType<EventRow>().ToArray(),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<DocumentsOutcome> QueryPageAsync(
        string collection,
        FilterNode where,
        IReadOnlyList<SortSpec> sort,
        IReadOnlyList<string> select,
        CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            collection,
            new QueryRequest(Where: where, Sort: sort, Select: select, Limit: ScanPageSize, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => r.Items,
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static FilterNode Gt(string field, string value) =>
        new(FilterOperator.Gt, field, BuildElement(writer => writer.WriteStringValue(value)));

    private static FilterNode InIds(string[] ids) =>
        new(FilterOperator.In, "id", BuildElement(writer =>
        {
            writer.WriteStartArray();
            foreach (var id in ids)
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
        }));

    private static FilterNode NotNull(string field) =>
        new(FilterOperator.IsNull, field, BuildElement(static writer => writer.WriteBooleanValue(false)));
}
