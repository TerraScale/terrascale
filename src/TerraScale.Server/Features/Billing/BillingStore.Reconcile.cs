using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed record ReconcileTarget(string SubscriptionId, string? CustomerId, long? TieAt);

public sealed record ReconcileOwner(string UserId, string? CustomerId, IReadOnlyList<ReconcileTarget> Targets);

public readonly union ReconcileOwnersOutcome(IReadOnlyList<ReconcileOwner>, BillingStorageError);

public readonly union ReconcileOwnerOutcome(ReconcileOwner, BillingNotFound, BillingStorageError);

public readonly record struct ReconcileRecorded(int Written);

public readonly union ReconcileRecordOutcome(ReconcileRecorded, BillingStorageError);

public readonly record struct CustomerSoleCarrier(string CustomerId);

public readonly record struct CustomerShared(string CustomerId);

public readonly union CustomerCarriersOutcome(CustomerSoleCarrier, CustomerShared, BillingStorageError);

public sealed partial class BillingStore
{
    public static readonly TimeSpan ReconcileMargin = TimeSpan.FromHours(6);

    private const string ReconcileRowPrefix = "TSREC_";

    private static bool IsReconcileRow(EventRow row) =>
        row.EventId.StartsWith(ReconcileRowPrefix, StringComparison.Ordinal);

    private static DateTimeOffset? DueAt(SubscriptionState state) =>
        IsTerminalStatus(state.Status) ? null
        : !state.StripeKnown || state.TieAt is not null || state.Status is not (ActiveStatus or TrialingStatus) || state.PeriodEnd is not { } periodEnd ? DateTimeOffset.MinValue
        : state.LastHeard <= periodEnd.ToUnixTimeSeconds() ? periodEnd + ReconcileMargin
        : null;

    private static bool DueForReconcile(SubscriptionState state, DateTimeOffset now) =>
        DueAt(state) is { } dueAt && dueAt < now;

    public async ValueTask<ReconcileOwnerOutcome> PlanReconcileAsync(string userId, CancellationToken cancellationToken)
    {
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await PlanReconcileAsync(userId, doc, cancellationToken),
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ReconcileOwnerOutcome> PlanReconcileAsync(string userId, StoredDocument account, CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        var now = timeProvider.GetUtcNow();
        return sources switch
        {
            AccountSources found => Owner(userId, found, Derive(userId, found, null), now),
            BillingStorageError s => s,
        };
    }

    private static ReconcileOwner Owner(string userId, AccountSources sources, Derived derived, DateTimeOffset now) =>
        new(
            userId,
            CustomerOf(sources.Account, derived.All),
            [
                .. derived.All
                    .Where(state => DueForReconcile(state, now))
                    .Select(state => new ReconcileTarget(state.SubscriptionId, state.CustomerId ?? AccountCustomer(sources.Account), state.TieAt)),
            ]);

    public async ValueTask<ReconcileRecordOutcome> RecordReconcileAnswersAsync(
        string userId,
        IReadOnlyList<StripeSubscriptionAnswer> answers,
        CancellationToken cancellationToken)
    {
        var recorded = await RecordAnswersUnderGateAsync(userId, answers, cancellationToken);
        return recorded switch
        {
            ReconcileRecorded { Written: > 0 } done => await ProjectAnswersAsync(userId, done, cancellationToken),
            ReconcileRecorded done => done,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ReconcileRecordOutcome> ProjectAnswersAsync(string userId, ReconcileRecorded done, CancellationToken cancellationToken)
    {
        var billing = await ReadAccountBillingAsync(userId, cancellationToken);
        return billing switch
        {
            AccountBilling => done,
            BillingNotFound => done,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ReconcileRecordOutcome> RecordAnswersUnderGateAsync(
        string userId,
        IReadOnlyList<StripeSubscriptionAnswer> answers,
        CancellationToken cancellationToken)
    {
        await using var lease = await _accountGates.AcquireAsync(userId, cancellationToken);
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        var sources = account switch
        {
            StoredDocument doc => await ReadAccountSourcesAsync(userId, doc, cancellationToken),
            BillingNotFound => new AccountSources(null, [], []),
            BillingStorageError s => s,
        };
        return sources switch
        {
            AccountSources { Account: not null } found => await InsertAnswersAsync(AnswerRows(userId, found, answers), cancellationToken),
            AccountSources => new ReconcileRecorded(0),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ReconcileRecordOutcome> InsertAnswersAsync(List<EventRow> rows, CancellationToken cancellationToken)
    {
        var written = 0;
        foreach (var row in rows)
        {
            var step = await InsertAnswerAsync(row, written, cancellationToken);
            if (step is BillingStorageError failed)
            {
                return failed;
            }

            written = step switch
            {
                ReconcileRecorded added => added.Written,
                BillingStorageError => written,
            };
        }

        return new ReconcileRecorded(written);
    }

    private async ValueTask<ReconcileRecordOutcome> InsertAnswerAsync(EventRow row, int written, CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(Db, BillingEventsCol, EventDocument(row, RowPayload("stripe_subscription", row)), row.EventId, cancellationToken);
        return inserted switch
        {
            StoredDocument => new ReconcileRecorded(written + 1),
            UniqueConstraintFailure => new ReconcileRecorded(written),
            ForeignKeyFailure fk => Failed(fk),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static List<EventRow> AnswerRows(string userId, AccountSources sources, IReadOnlyList<StripeSubscriptionAnswer> answers)
    {
        var current = sources;
        var rows = new List<EventRow>();
        foreach (var answer in answers)
        {
            if (answer.UserId is { } owner && owner != userId)
            {
                continue;
            }

            var before = Derive(userId, current, null).All.FirstOrDefault(state => state.SubscriptionId == answer.SubscriptionId);
            if (before is null && (IsTerminalStatus(answer.Status) || current.Rows.Any(row => row.SubscriptionId == answer.SubscriptionId)))
            {
                continue;
            }

            var row = AnswerRow(userId, answer, before?.LatestStatusEventId, current.Plans);
            var next = current with { Rows = [.. current.Rows, row] };
            var after = Derive(userId, next, null).All.FirstOrDefault(state => state.SubscriptionId == answer.SubscriptionId);
            if (before is { StripeKnown: true, TieAt: null } known && after is { } changed && SameState(known, changed))
            {
                continue;
            }

            rows.Add(row);
            current = next;
        }

        return rows;
    }

    private static EventRow AnswerRow(string userId, StripeSubscriptionAnswer answer, string? supersedes, IReadOnlyList<PlanInfo> plans)
    {
        var id = RowHash(
            answer.SubscriptionId,
            answer.Status,
            answer.CurrentPeriodEnd?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            answer.PriceId ?? answer.PlanSlug,
            answer.CancelAtPeriodEnd ? "cancel" : "keep",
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
            QueryResponse { Items.Count: 0 } => new CustomerSoleCarrier(customerId),
            QueryResponse => new CustomerShared(customerId),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }
}
