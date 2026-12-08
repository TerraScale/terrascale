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

public sealed partial class BillingStore
{
    public static readonly TimeSpan ReconcileMargin = TimeSpan.FromHours(6);

    private const int ScanPageSize = 1000;

    private static readonly string[] AccountScanFields =
        ["user_id", "stripe_subscription_id", "stripe_customer_id", "status", "current_period_end", "cancel_at_period_end"];

    private readonly record struct ScanPage(IReadOnlyList<StoredDocument> Items, string? Failure);

    private readonly record struct InsertStep(int Added, string? Failure);

    private readonly record struct DueSubscription(SubscriptionState State, string? UserId);

    public async ValueTask<ReconcileOwnersOutcome> FindReconcileOwnersAsync(CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        return plans switch
        {
            IReadOnlyList<PlanInfo> known => await FindReconcileOwnersAsync(PlanKeys(known), cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ReconcileOwnersOutcome> FindReconcileOwnersAsync(Dictionary<string, PlanInfo> plans, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var due = new List<DueSubscription>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var group = new List<EventRow>();
        FilterNode? after = null;
        while (true)
        {
            var page = await ScanAsync(
                BillingEventsCol,
                after is { } cursor ? new FilterNode(FilterOperator.And, Children: [NotNull(RowSubscriptionField), cursor]) : NotNull(RowSubscriptionField),
                [new SortSpec(RowSubscriptionField), new SortSpec("id")],
                RowFields,
                cancellationToken);
            if (page.Failure is { } failure)
            {
                return new BillingStorageError(failure);
            }

            foreach (var row in page.Items.Select(RowFromDocument).OfType<EventRow>())
            {
                if (group.Count > 0 && group[0].SubscriptionId != row.SubscriptionId)
                {
                    CloseGroup(group, plans, now, due, seen);
                }

                group.Add(row);
            }

            if (page.Items.Count < ScanPageSize)
            {
                CloseGroup(group, plans, now, due, seen);
                return await OwnersAsync(due, seen, now, cancellationToken);
            }

            after = AfterRow(page.Items[^1]);
        }
    }

    private static FilterNode AfterRow(StoredDocument last)
    {
        var subscription = BuildElement(writer => writer.WriteStringValue(OptionalString(last.Data, RowSubscriptionField)));
        var id = BuildElement(writer => writer.WriteStringValue(last.Id));
        return new FilterNode(
            FilterOperator.Or,
            Children:
            [
                new FilterNode(FilterOperator.Gt, RowSubscriptionField, subscription),
                new FilterNode(
                    FilterOperator.And,
                    Children: [new FilterNode(FilterOperator.Eq, RowSubscriptionField, subscription), new FilterNode(FilterOperator.Gt, "id", id)]),
            ]);
    }

    private static void CloseGroup(List<EventRow> group, Dictionary<string, PlanInfo> plans, DateTimeOffset now, List<DueSubscription> due, HashSet<string> seen)
    {
        if (group is not [{ SubscriptionId: { } subscriptionId }, ..])
        {
            return;
        }

        seen.Add(subscriptionId);
        var state = FromRows(subscriptionId, group, plans);
        if (DueForReconcile(state, now))
        {
            due.Add(new DueSubscription(state, group.Select(static row => row.UserId).FirstOrDefault(static id => id is not null)));
        }

        group.Clear();
    }

    private async ValueTask<ReconcileOwnersOutcome> OwnersAsync(List<DueSubscription> due, HashSet<string> seen, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var customers = new Dictionary<string, string>(StringComparer.Ordinal);
        string? after = null;
        while (true)
        {
            var filter = new FilterNode(FilterOperator.Or, Children: [NotNull("stripe_subscription_id"), NotNull("stripe_customer_id")]);
            var page = await ScanAsync(
                SubscriptionsCol,
                after is { } cursor ? new FilterNode(FilterOperator.And, Children: [filter, new FilterNode(FilterOperator.Gt, "id", BuildElement(writer => writer.WriteStringValue(cursor)))]) : filter,
                [new SortSpec("id")],
                AccountScanFields,
                cancellationToken);
            if (page.Failure is { } failure)
            {
                return new BillingStorageError(failure);
            }

            foreach (var account in page.Items)
            {
                if (OptionalString(account.Data, "user_id") is not { } userId)
                {
                    continue;
                }

                if (OptionalString(account.Data, "stripe_customer_id") is { } customer)
                {
                    customers.TryAdd(customer, userId);
                }

                if (DocumentState(account) is { } legacy && !seen.Contains(legacy.SubscriptionId) && DueForReconcile(legacy, now))
                {
                    due.Add(new DueSubscription(legacy, userId));
                }
            }

            if (page.Items.Count < ScanPageSize)
            {
                return Owners(due, customers);
            }

            after = page.Items[^1].Id;
        }
    }

    private static List<ReconcileOwner> Owners(List<DueSubscription> due, Dictionary<string, string> customers) =>
    [
        .. due
            .Select(item => (Owner: item.UserId ?? (item.State.CustomerId is { } customer && customers.TryGetValue(customer, out var user) ? user : null), item.State))
            .Where(static item => item.Owner is not null)
            .GroupBy(static item => item.Owner!, StringComparer.Ordinal)
            .Select(static owner => new ReconcileOwner(
                owner.Key,
                null,
                [.. owner.Select(static item => new ReconcileTarget(item.State.SubscriptionId, item.State.CustomerId, item.State.TieAt))])),
    ];

    private async ValueTask<ScanPage> ScanAsync(string collection, FilterNode where, IReadOnlyList<SortSpec> sort, IReadOnlyList<string> select, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            collection,
            new QueryRequest(Where: where, Sort: sort, Select: select, Limit: ScanPageSize, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new ScanPage(r.Items, null),
            CollectionNotFound nf => new ScanPage([], Failed(nf).Message),
            EngineValidationFailure v => new ScanPage([], v.Message),
            StorageFailure s => new ScanPage([], s.Detail),
        };
    }

    private static FilterNode NotNull(string field) =>
        new(FilterOperator.IsNull, field, BuildElement(static writer => writer.WriteBooleanValue(false)));

    private static bool DueForReconcile(SubscriptionState state, DateTimeOffset now) =>
        !IsTerminalStatus(state.Status)
        && (!state.StripeKnown
            || state.TieAt is not null
            || state.Status is not (ActiveStatus or TrialingStatus)
            || state.PeriodEnd is not { } periodEnd
            || (periodEnd + ReconcileMargin < now && state.LastHeard <= periodEnd.ToUnixTimeSeconds()));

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
            var inserted = await engine.InsertDocumentAsync(Db, BillingEventsCol, EventDocument(row, RowPayload("stripe_subscription", row)), row.EventId, cancellationToken);
            var step = inserted switch
            {
                StoredDocument => new InsertStep(1, null),
                UniqueConstraintFailure => new InsertStep(0, null),
                ForeignKeyFailure fk => new InsertStep(0, fk.Detail),
                CollectionNotFound nf => new InsertStep(0, Failed(nf).Message),
                DocumentNotFound dnf => new InsertStep(0, Failed(dnf).Message),
                EngineValidationFailure v => new InsertStep(0, v.Message),
                StorageFailure s => new InsertStep(0, s.Detail),
            };
            if (step.Failure is { } reason)
            {
                return new BillingStorageError(reason);
            }

            written += step.Added;
        }

        return new ReconcileRecorded(written);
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
            if (before is { StripeKnown: true } known && after is { } changed && SameState(known, changed))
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
            $"tsrec_{id}",
            ReconciledEvent,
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
        && before.Plan?.Slug == after.Plan?.Slug
        && before.PeriodEnd == after.PeriodEnd;
}
