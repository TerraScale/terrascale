using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct AskDaily;

public readonly record struct AskHourly;

public readonly record struct AskAtOnce(long TieAt);

public readonly union ReconcileCadence(AskDaily, AskHourly, AskAtOnce);

public sealed record ReconcileTarget(string SubscriptionId, string? CustomerId, ReconcileCadence Cadence);

public sealed record ReconcileOwner(string UserId, string? CustomerId, IReadOnlyList<ReconcileTarget> Targets, IReadOnlyList<string> CheckoutCustomers);

public readonly record struct ReconcileOwnerGone(string UserId, IReadOnlyList<string> CheckoutCustomers);

public readonly union ReconcileOwnersOutcome(IReadOnlyList<ReconcileOwner>, BillingStorageError);

public readonly union ReconcileOwnerOutcome(ReconcileOwner, ReconcileOwnerGone, BillingStorageError);

public sealed record UnattributedSubscription(string SubscriptionId, string? CustomerId);

public readonly record struct ReconcileRecorded(int Written, IReadOnlyList<UnattributedSubscription> Unattributed);

public readonly union ReconcileRecordOutcome(ReconcileRecorded, BillingStorageError);

public readonly record struct CustomerSoleCarrier;

public readonly record struct CustomerShared;

public readonly union CustomerCarriersOutcome(CustomerSoleCarrier, CustomerShared, BillingStorageError);

public readonly record struct SharedCustomers(IReadOnlySet<string> CustomerIds, IReadOnlySet<string>? SoleCustomerIds = null);

public readonly union SharedCustomersOutcome(SharedCustomers, BillingStorageError);

public sealed partial class BillingStore
{
    public static readonly TimeSpan ReconcileMargin = TimeSpan.FromHours(6);

    private const string ReconcileRowPrefix = "TSREC_";

    private static bool IsReconcileRow(EventRow row) =>
        row.EventId.StartsWith(ReconcileRowPrefix, StringComparison.Ordinal);

    public async ValueTask<ReconcileOwnerOutcome> PlanReconcileAsync(string userId, CancellationToken cancellationToken)
    {
        if (await systemStore.IsVerifiedPlatformOwnerAsync(userId, cancellationToken))
        {
            return new ReconcileOwner(userId, null, [], []);
        }

        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await PlanReconcileAsync(userId, doc, cancellationToken),
            BillingNotFound => await GoneOwnerAsync(userId, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ReconcileOwnerOutcome> GoneOwnerAsync(string userId, CancellationToken cancellationToken)
    {
        var rows = await ReadEventDocumentsAsync(Eq(RowUserField, userId), cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> docs => GoneOwnerFromRows(userId, [.. docs.Select(RowFromDocument).OfType<EventRow>()], timeProvider.GetUtcNow()),
            BillingStorageError s => s,
        };
    }

    private static ReconcileOwnerGone GoneOwnerFromRows(string userId, IReadOnlyList<EventRow> rows, DateTimeOffset now)
    {
        var checkoutCustomers = OpenCheckoutCustomers(rows, [], now);
        var activeSubCustomers = rows
            .Where(static row => row.SubscriptionId is { } subId && PaymentProviderIds.IsStripeSubscription(subId))
            .GroupBy(static row => row.SubscriptionId!, StringComparer.Ordinal)
            .Where(static group => !group.Any(static row => IsTerminalStatus(row.Status)))
            .SelectMany(static group => group.Select(static row => row.CustomerId))
            .OfType<string>()
            .Where(PaymentProviderIds.IsStripeCustomer);
        return new ReconcileOwnerGone(
            userId,
            [.. checkoutCustomers.Concat(activeSubCustomers).Distinct(StringComparer.Ordinal)]);
    }

    private async ValueTask<ReconcileOwnerOutcome> PlanReconcileAsync(string userId, StoredDocument account, CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        var now = timeProvider.GetUtcNow();
        return sources switch
        {
            AccountSources found => Owner(userId, found, Derive(userId, found, null, now), now),
            BillingStorageError s => s,
        };
    }

    private static ReconcileOwner Owner(string userId, AccountSources sources, Derived derived, DateTimeOffset now) =>
        new(
            userId,
            CustomerOf(sources, derived.All),
            [
                .. derived.All
                    .Select(state => (State: state, Cadence: CadenceOf(state, now)))
                    .Where(static item => item.Cadence is not null)
                    .Select(item => new ReconcileTarget(item.State.SubscriptionId, item.State.CustomerId ?? AccountCustomer(sources.Account), item.Cadence!.Value)),
            ],
            OpenCheckoutCustomers(sources.Rows, derived.All, now));

    public async ValueTask<ReconcileRecordOutcome> RecordReconcileAnswersAsync(
        string userId,
        IReadOnlyList<StripeSubscriptionAnswer> answers,
        CancellationToken cancellationToken)
    {
        await using var lease = await _accountGates.AcquireAsync(userId, cancellationToken);
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        var sources = account switch
        {
            StoredDocument doc => await ReadAccountSourcesAsync(userId, doc, cancellationToken),
            BillingNotFound => new AccountSources(null, CachedPlans.Empty, []),
            BillingStorageError s => s,
        };
        return sources switch
        {
            AccountSources { Account: not null } found => await AttributeThenInsertAsync(userId, found, answers, cancellationToken),
            AccountSources => new ReconcileRecorded(0, []),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ReconcileRecordOutcome> AttributeThenInsertAsync(
        string userId,
        AccountSources sources,
        IReadOnlyList<StripeSubscriptionAnswer> answers,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var held = HeldSubscriptions(userId, sources, now);
        var unlabelled = answers
            .Where(answer => answer.UserId is null && !IsTerminalStatus(answer.Status) && !held.Contains(answer.SubscriptionId))
            .ToArray();
        var customers = unlabelled.Select(static answer => answer.CustomerId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var shared = await SharedCustomersAsync(userId, customers, cancellationToken);
        return shared switch
        {
            SharedCustomers found => await InsertAttributedAsync(
                userId,
                sources,
                answers,
                [.. unlabelled.Where(answer => answer.CustomerId is not { } customer || found.CustomerIds.Contains(customer))],
                cancellationToken),
            BillingStorageError s => s,
        };
    }

    private static HashSet<string> HeldSubscriptions(string userId, AccountSources sources, DateTimeOffset now) =>
        Derive(userId, sources, null, now).All
            .Select(static state => state.SubscriptionId)
            .Append(sources.Account is { } account && DocumentState(account) is { } legacy ? legacy.SubscriptionId : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    private async ValueTask<SharedCustomersOutcome> SharedCustomersAsync(
        string userId,
        string[] customers,
        CancellationToken cancellationToken)
    {
        HashSet<string>? shared = null;
        HashSet<string>? sole = null;
        for (var i = 0; i < customers.Length; i++)
        {
            var customer = customers[i];
            var carriers = await CustomerCarriersAsync(userId, customer, cancellationToken);
            switch (carriers)
            {
                case CustomerSoleCarrier:
                    (sole ??= new HashSet<string>(StringComparer.Ordinal)).Add(customer);
                    break;
                case CustomerShared:
                    (shared ??= new HashSet<string>(StringComparer.Ordinal)).Add(customer);
                    break;
                case BillingStorageError s:
                    return s;
            }
        }

        return new SharedCustomers(shared ?? new HashSet<string>(StringComparer.Ordinal), sole);
    }

    private async ValueTask<ReconcileRecordOutcome> InsertAttributedAsync(
        string userId,
        AccountSources sources,
        IReadOnlyList<StripeSubscriptionAnswer> answers,
        StripeSubscriptionAnswer[] unattributed,
        CancellationToken cancellationToken)
    {
        var skipped = unattributed.Select(static answer => answer.SubscriptionId).ToHashSet(StringComparer.Ordinal);
        var attributed = answers.Where(answer => !skipped.Contains(answer.SubscriptionId)).ToArray();
        var now = timeProvider.GetUtcNow();
        var rows = AnswerRows(userId, sources, attributed, now);
        var inserted = await InsertAnswersAsync(rows, 0, 0, cancellationToken);
        if (inserted is ReconcileRecorded { Written: > 0 } && sources.Account is { } account)
        {
            var updated = sources with { Rows = [.. sources.Rows, .. rows] };
            var previous = View(userId, sources, Derive(userId, sources, null, now));
            var next = View(userId, updated, Derive(userId, updated, null, now));
            switch (previous, next)
            {
                case (BillingStorageError failure, AccountView or BillingStorageError):
                    return failure;
                case (AccountView, BillingStorageError error):
                    return error;
                case (AccountView before, AccountView after):
                    var refresh = await ProjectViewAsync(userId, account, rows.MaxBy(static row => row.Created)!,
                        before, after, [], cancellationToken);
                    if (refresh.Transition is { } transition)
                    {
                        switch (await billingEmails.NotifyTransitionAsync(transition, cancellationToken))
                        {
                            case BillingEmailsQueued:
                                break;
                            case BillingEmailsSkipped or SystemStorageError:
                                LogReconcileEmailSkipped(logger);
                                break;
                        }
                    }
                    break;
            }
        }
        return inserted switch
        {
            ReconcileRecorded done => done with { Unattributed = [.. unattributed.Select(static answer => new UnattributedSubscription(answer.SubscriptionId, answer.CustomerId))] },
            BillingStorageError s => s,
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not queue a reconciled billing notification.")]
    private static partial void LogReconcileEmailSkipped(ILogger logger);

    private async ValueTask<ReconcileRecordOutcome> InsertAnswersAsync(List<EventRow> rows, int next, int written, CancellationToken cancellationToken) =>
        next >= rows.Count
            ? new ReconcileRecorded(written, [])
            : (await InsertAnswerAsync(rows[next], written, cancellationToken)) switch
            {
                ReconcileRecorded added => await InsertAnswersAsync(rows, next + 1, added.Written, cancellationToken),
                BillingStorageError failed => failed,
            };

    private async ValueTask<ReconcileRecordOutcome> InsertAnswerAsync(EventRow row, int written, CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(Db, BillingEventsCol, EventDocument(row, RowPayload("stripe_subscription", row)), row.EventId, cancellationToken);
        return inserted switch
        {
            StoredDocument => new ReconcileRecorded(written + 1, []),
            UniqueConstraintFailure => new ReconcileRecorded(written, []),
            ForeignKeyFailure fk => Failed(fk),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static List<EventRow> AnswerRows(string userId, AccountSources sources, IReadOnlyList<StripeSubscriptionAnswer> answers, DateTimeOffset now)
    {
        var current = sources;
        var rows = new List<EventRow>();
        foreach (var answer in answers)
        {
            if (answer.UserId is { } owner && owner != userId)
            {
                continue;
            }

            var before = Derive(userId, current, null, now).All.FirstOrDefault(state => state.SubscriptionId == answer.SubscriptionId);
            if (before is null && (IsTerminalStatus(answer.Status)
                || current.Rows.Any(row => row.SubscriptionId == answer.SubscriptionId
                    && (answer.UserId is null || (row.UserId is { } other && other != userId)))))
            {
                continue;
            }

            var row = AnswerRow(userId, answer, before?.LatestStatusEventId, current.Plans);
            var next = current with { Rows = [.. current.Rows, row] };
            var after = Derive(userId, next, null, now).All.FirstOrDefault(state => state.SubscriptionId == answer.SubscriptionId);
            if (before is { StripeKnown: true, TieAt: null } known && after is { } changed && SameState(known, changed))
            {
                continue;
            }

            rows.Add(row);
            current = next;
        }

        return rows;
    }

    private static EventRow AnswerRow(string userId, StripeSubscriptionAnswer answer, string? supersedes, CachedPlans plans)
    {
        var id = RowHash(
            answer.SubscriptionId,
            answer.Status,
            answer.CurrentPeriodEnd?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            answer.PriceId ?? answer.PlanSlug,
            answer.CancelAtPeriodEnd ? "cancel" : "keep",
            answer.AnsweredAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            supersedes);
        var answered = new VerifiedStripeEvent(
            $"{ReconcileRowPrefix}{id}",
            SubscriptionUpdatedEvent,
            default,
            answer.CustomerId,
            answer.SubscriptionId,
            userId,
            answer.PlanSlug,
            answer.PriceId,
            answer.Status,
            answer.CurrentPeriodEnd,
            answer.CancelAtPeriodEnd,
            Created: answer.AnsweredAt,
            SubscriptionCreated: answer.SubscriptionCreated);
        return Extract(answered, userId, plans).Row;
    }

    private static bool SameState(SubscriptionState before, SubscriptionState after) =>
        MapStripeStatus(before.Status) == MapStripeStatus(after.Status)
        && before.CancelAtPeriodEnd == after.CancelAtPeriodEnd
        && before.Plan?.Id == after.Plan?.Id
        && before.PeriodEnd == after.PeriodEnd;

    public async ValueTask<CustomerCarriersOutcome> CustomerCarriersAsync(string userId, string customerId, CancellationToken cancellationToken)
    {
        var accounts = await AnyOtherCarrierAsync(SubscriptionsCol, "stripe_customer_id", "user_id", customerId, userId, cancellationToken);
        return accounts switch
        {
            CustomerSoleCarrier => await AnyOtherCarrierAsync(BillingEventsCol, RowCustomerField, RowUserField, customerId, userId, cancellationToken),
            CustomerShared shared => shared,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<CustomerCarriersOutcome> AnyOtherCarrierAsync(
        string collection,
        string customerField,
        string userField,
        string customerId,
        string userId,
        CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            collection,
            new QueryRequest(
                Where: new FilterNode(
                    FilterOperator.And,
                    Children:
                    [
                        Eq(customerField, customerId),
                        NotNull(userField),
                        new FilterNode(FilterOperator.Neq, userField, BuildElement(writer => writer.WriteStringValue(userId))),
                    ]),
                Select: [userField],
                Limit: 1,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse { Items.Count: 0 } => new CustomerSoleCarrier(),
            QueryResponse => new CustomerShared(),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }
}
