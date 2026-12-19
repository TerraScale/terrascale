using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server.Features.Billing;

public sealed record SharedStripeCustomer(string CustomerId, IReadOnlyList<string> UserIds);

public sealed partial class BillingStore
{
    public static readonly TimeSpan CheckoutWatchMargin = TimeSpan.FromHours(1);

    private const long CheckoutSlackSeconds = 300;

    private static readonly TimeSpan CheckoutScanAge = TimeSpan.FromHours(26);

    private readonly Dictionary<string, CheckoutWatch> _checkoutWatch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _customerCarriers = new(StringComparer.Ordinal);

    private sealed record CheckoutWatch(string UserId, string CustomerId, DateTimeOffset ExpiresAt);

    public string ReconcileNodeId => engine.NodeId;

    private static ReconcileCadence? CadenceOf(SubscriptionState state, DateTimeOffset now) =>
        !PaymentProviderIds.IsStripeSubscription(state.SubscriptionId) || IsTerminalStatus(state.Status) ? null
        : state.TieAt is { } tie ? new AskAtOnce(tie)
        : !state.StripeKnown || state.Status is not (ActiveStatus or TrialingStatus) || state.PeriodEnd is not { } periodEnd ? new AskHourly()
        : state.LastHeard <= periodEnd.ToUnixTimeSeconds() && periodEnd + ReconcileMargin < now ? new AskHourly()
        : new AskDaily();

    private static IReadOnlyList<string> OpenCheckoutCustomers(IReadOnlyList<EventRow> rows, IReadOnlyList<SubscriptionState> states, DateTimeOffset now) =>
    [
        .. rows
            .Where(row => row is { EventType: CheckoutOpenedEvent, CustomerId: not null, PeriodEnd: { } expires } && expires + CheckoutWatchMargin > now
                && !states.Any(state => !IsTerminalStatus(state.Status) && state.Created >= row.Created - CheckoutSlackSeconds))
            .Select(static row => row.CustomerId!)
            .Distinct(StringComparer.Ordinal),
    ];

    private List<ReconcileOwner> ReconcileCandidates(DateTimeOffset now)
    {
        foreach (var expired in _checkoutWatch.Where(entry => entry.Value.ExpiresAt + CheckoutWatchMargin <= now).Select(static entry => entry.Key).ToArray())
        {
            _checkoutWatch.Remove(expired);
        }

        var targets = _reconcileWatch.Values
            .Select(watch => (Owner: watch.UserId ?? (watch.CustomerId is { } customer && _customerOwners.TryGetValue(customer, out var user) ? user : null), Watch: watch, Cadence: CadenceOf(watch.State, now)))
            .Where(static item => item.Owner is not null && item.Cadence is not null)
            .ToLookup(static item => item.Owner!, StringComparer.Ordinal);
        var checkouts = _checkoutWatch.Values.ToLookup(static watch => watch.UserId, StringComparer.Ordinal);
        return
        [
            .. targets.Select(static group => group.Key)
                .Union(checkouts.Select(static group => group.Key), StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(owner => new ReconcileOwner(
                    owner,
                    null,
                    [.. targets[owner].Select(static item => new ReconcileTarget(item.Watch.SubscriptionId, item.Watch.CustomerId, item.Cadence!.Value))],
                    [.. checkouts[owner].Select(static watch => watch.CustomerId).Distinct(StringComparer.Ordinal)])),
        ];
    }

    public IReadOnlyList<SharedStripeCustomer> SharedStripeCustomers() =>
    [
        .. _customerCarriers
            .Where(static entry => entry.Value.Count > 1)
            .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
            .Select(static entry => new SharedStripeCustomer(entry.Key, [.. entry.Value.Order(StringComparer.Ordinal)])),
    ];

    private void Carry(string customerId, string userId)
    {
        if (!_customerCarriers.TryGetValue(customerId, out var users))
        {
            users = new HashSet<string>(StringComparer.Ordinal);
            _customerCarriers[customerId] = users;
        }

        users.Add(userId);
    }

    private void Uncarry(string customerId, string userId)
    {
        if (_customerCarriers.TryGetValue(customerId, out var users) && users.Remove(userId) && users.Count == 0)
        {
            _customerCarriers.Remove(customerId);
        }
    }

    private void WatchCheckout(StoredDocument row)
    {
        if (OptionalString(row.Data, RowUserField) is { } userId
            && OptionalString(row.Data, RowCustomerField) is { } customerId
            && OptionalDate(row.Data, RowPeriodEndField) is { } expiresAt)
        {
            _checkoutWatch[row.Id] = new CheckoutWatch(userId, customerId, expiresAt);
        }
    }

    private async ValueTask<ScanProgress> ScanCheckoutsPageAsync(string? after, CancellationToken cancellationToken)
    {
        var recent = new FilterNode(
            FilterOperator.And,
            Children:
            [
                Eq(EventTypeField, CheckoutOpenedEvent),
                new FilterNode(FilterOperator.Gt, EventCreatedField, BuildElement(writer => writer.WriteNumberValue((timeProvider.GetUtcNow() - CheckoutScanAge).ToUnixTimeSeconds()))),
            ]);
        var page = await QueryPageAsync(
            BillingEventsCol,
            after is { } cursor ? new FilterNode(FilterOperator.And, Children: [recent, Gt("id", cursor)]) : recent,
            SortByIdAsc,
            ChangedRowFields,
            cancellationToken);
        return page switch
        {
            IReadOnlyList<StoredDocument> items => WatchCheckouts(items, items.Count < ScanPageSize ? new ScanFinished() : new ScanMore(items[^1].Id)),
            BillingStorageError s => s,
        };
    }

    private ScanProgress WatchCheckouts(IReadOnlyList<StoredDocument> items, ScanProgress next)
    {
        foreach (var row in items)
        {
            WatchCheckout(row);
        }

        return next;
    }
}
