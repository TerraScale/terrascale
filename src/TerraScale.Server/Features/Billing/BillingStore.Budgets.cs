using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct BudgetRejected(string Reason);
public readonly union BudgetUpdateOutcome(RequestBudget, BudgetRejected, BillingStorageError);

public sealed partial class BillingStore
{
    private const string RequestBudgets = "request_budgets";
    private const string RequestAlerts = "request_alerts";
    private const int MaximumBudgetCents = 100_000;
    private readonly KeyedGatePool _budgetGates = new();

    private readonly record struct BudgetState(int Rate, int Cap, long Included, long Start, long? Stopped)
    {
        public long Limit => Cap > 0 && Stopped is null ? Start + (long)Cap * 1_000_000 / Rate : Included;

        public long Excess(long total) => Cap == 0 ? 0 : Math.Clamp(
            (Stopped ?? total) - Start, 0, (long)Cap * 1_000_000 / Rate);

        public decimal Exact(long total) => Excess(total) * (decimal)Rate / 1_000_000m;

        public int Charge(long total) => (int)decimal.Round(Exact(total), 0, MidpointRounding.AwayFromZero);

        public RequestBudget? Estimate(long total) =>
            Rate == 0 ? null : new RequestBudget(Rate, Cap, Limit, Excess(total), Charge(total), Stopped.HasValue);
    }

    private readonly union BudgetReadOutcome(BudgetState, BillingStorageError);

    private static int? AlertPercent(PlanInfo plan, long used)
    {
        if (plan.Slug is not ("free" or "hobby" or "pro") || plan.Limits.MaxMonthlyRequests <= 0)
        {
            return null;
        }

        return ThresholdPercent(used, plan.Limits.MaxMonthlyRequests);
    }

    private static int? ThresholdPercent(long used, long limit)
    {
        if (limit <= 0)
        {
            return null;
        }

        return used >= limit ? 100 : used * 10m >= limit * 9m ? 90 : used * 10m >= limit * 8m ? 80 : null;
    }

    private string? BudgetCustomer(SubscriptionInfo subscription) =>
        config.PreviewUsageBilling ? "preview" : subscription.StripeCustomerId;

    private int BudgetRate(PlanInfo plan, SubscriptionInfo subscription, bool eligible = true, bool settlement = false) =>
        eligible
            && (config.AutomaticUsageBilling || config.PreviewUsageBilling) && plan is { Slug: "pro", PerMillionRequestsCents: { } rate }
            && subscription is { PlanSlug: "pro", StripeCustomerId.Length: > 0, StripeSubscriptionId.Length: > 0 }
            && PaymentProviderIds.IsStripeSubscription(subscription.StripeSubscriptionId)
            && (subscription.Status == ActiveStatus || (settlement && subscription.Status == PastDueStatus))
            ? rate
            : 0;

    private ValueTask<BudgetReadOutcome> ReadBudgetAsync(
        string userId, string period, PlanInfo plan, SubscriptionInfo subscription, bool eligible, CancellationToken cancellationToken) =>
        ReadBudgetAsync(userId, period, plan, subscription, eligible, settlement: false, cancellationToken);

    private ValueTask<BudgetReadOutcome> ReadBudgetAsync(
        string userId, string period, PlanInfo plan, SubscriptionInfo subscription, bool eligible, bool settlement, CancellationToken cancellationToken) =>
        ReadBudgetForSubscriptionAsync(
            userId, period, plan, subscription.StripeSubscriptionId,
            BudgetCustomer(subscription), BudgetRate(plan, subscription, eligible, settlement),
            subscription, cancellationToken);

    private async ValueTask<BudgetReadOutcome> ReadBudgetForSubscriptionAsync(
        string userId, string period, PlanInfo plan, string? subscriptionId, string? customer, int rate,
        SubscriptionInfo? subscription, CancellationToken cancellationToken)
    {
        var included = plan.Limits.MaxMonthlyRequests;
        var inactive = new BudgetState(0, 0, included, included, null);
        if (rate == 0 || !PaymentProviderIds.IsStripeSubscription(subscriptionId))
        {
            return inactive;
        }

        var result = await engine.GetDocumentAsync(Db, RequestBudgets, $"{userId}_{period}", cancellationToken: cancellationToken);
        return result switch
        {
            DocumentNotFound => new BudgetState(rate, 0, included, included, null),
            StoredDocument doc when OptionalString(doc.Data, "plan_slug") == plan.Slug
                && OptionalString(doc.Data, "stripe_customer") == customer
                && OptionalString(doc.Data, "subscription_id") == subscriptionId
                && OptionalLong(doc.Data, "stopped_at_requests") is { } stopped
                && OptionalLong(doc.Data, "cap_cents") is > 0 and <= MaximumBudgetCents
                && OptionalLong(doc.Data, "start_requests") >= included => new BudgetState(
                    (int)(OptionalLong(doc.Data, "rate_cents") is > 0 and var savedRate ? savedRate : rate),
                    (int)RequiredLong(doc.Data, "cap_cents"),
                    included,
                    RequiredLong(doc.Data, "start_requests"),
                    stopped),
            StoredDocument doc when OptionalString(doc.Data, "plan_slug") == plan.Slug
                && OptionalString(doc.Data, "stripe_customer") == customer
                && OptionalString(doc.Data, "subscription_id") == subscriptionId
                && OptionalLong(doc.Data, "rate_cents") == rate
                && (subscription is null || OptionalLong(doc.Data, "epoch_at") is not { } epochAt || OptionalLong(doc.Data, "epoch_count") == BreaksSince(subscription, epochAt))
                && OptionalLong(doc.Data, "cap_cents") is > 0 and <= MaximumBudgetCents
                && OptionalLong(doc.Data, "start_requests") >= included => new BudgetState(
                    rate, (int)RequiredLong(doc.Data, "cap_cents"), included,
                    RequiredLong(doc.Data, "start_requests"), OptionalLong(doc.Data, "stopped_at_requests")),
            StoredDocument => new BudgetState(rate, 0, included, included, null),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<QuotaCheckOutcome> AccountQuotaAsync(
        AccountBilling billing, string userId, string period, long used, CancellationToken cancellationToken)
    {
        var plan = billing.Effective;
        var limit = plan.Limits.MaxMonthlyRequests;
        var eligible = EligibleUsage(billing);
        if (BudgetRate(plan, billing.Subscription, eligible) > 0)
        {
            var budget = await ReadBudgetAsync(userId, period, plan, billing.Subscription, eligible, cancellationToken);
            switch (budget)
            {
                case BudgetState state:
                    limit = state.Limit;
                    break;
                case BillingStorageError error when used >= limit:
                    return error;
                case BillingStorageError:
                    break;
            }
        }
        return Evaluate(MonthlyRequestsResource, plan, limit, used);
    }

    public async ValueTask<BudgetUpdateOutcome> SetBudgetAsync(string userId, SetRequestBudget request, CancellationToken cancellationToken)
    {
        if (request is null || request.CapCents is not { } capCents || capCents is < 0 or > MaximumBudgetCents || request.Period != CurrentPeriod())
        {
            return new BudgetRejected("Choose a budget of $0 to $1,000 for the current UTC month.");
        }

        await using var lease = await _budgetGates.AcquireAsync(userId, cancellationToken);
        var account = await ReadAccountPlanAsync(userId, cancellationToken);
        return account switch
        {
            AccountPlan current when current.Effective.Slug == request.PlanSlug &&
                request.RateCentsPerMillion > 0 && BudgetRate(current.Effective, current.Subscription, current.UsageEligible) == request.RateCentsPerMillion =>
                await WriteBudgetAsync(userId, current, request, capCents, cancellationToken),
            AccountPlan { Effective.Slug: "hobby" } => new BudgetRejected("Hobby has a fixed database operation allowance. Upgrade to Pro for extra operations."),
            AccountPlan => new BudgetRejected("Request overages are unavailable for this plan or the rate has changed."),
            BillingStorageError error => error,
        };
    }

    private async ValueTask<BudgetUpdateOutcome> WriteBudgetAsync(
        string userId, AccountPlan account, SetRequestBudget request, int capCents, CancellationToken cancellationToken)
    {
        var prior = await ReadBudgetAsync(userId, request.Period, account.Effective, account.Subscription, account.UsageEligible, cancellationToken);
        return prior switch
        {
            BudgetState state when state.Stopped.HasValue && capCents == 0 =>
                await SumAccountRequestsAsync(userId, request.Period, cancellationToken) switch
                {
                    long used => state.Estimate(used)!,
                    BillingStorageError failure => failure,
                },
            BudgetState state when state.Rate == 0 || state.Stopped.HasValue ||
                (state.Cap > 0 && capCents > 0 && state.Cap != capCents) =>
                new BudgetRejected("Only one budget can be authorized in a UTC month. You can stop it at any time."),
            BudgetState state => await SumAccountRequestsAsync(userId, request.Period, cancellationToken) switch
            {
                long used => await SaveBudgetAsync(userId, account, request, capCents, state, used, cancellationToken),
                BillingStorageError failure => failure,
            },
            BillingStorageError error => error,
        };
    }

    private async ValueTask<BudgetUpdateOutcome> SaveBudgetAsync(
        string userId, AccountPlan account, SetRequestBudget request, int capCents, BudgetState state, long used, CancellationToken cancellationToken)
    {
        if (request.Period != CurrentPeriod())
        {
            return new BudgetRejected("The billing month changed. Refresh usage before setting a budget.");
        }

        if (state.Cap == capCents)
        {
            return state.Estimate(used)!;
        }

        var id = $"{userId}_{request.Period}";
        var epoch = CurrentStorageEpoch(account.Subscription);
        var next = state.Cap > 0
            ? state with { Stopped = used }
            : state with { Cap = capCents, Start = Math.Max(used, state.Included) };
        var saved = state.Cap > 0
            ? await engine.UpdateDocumentAsync(Db, RequestBudgets, id,
                BuildObject(writer => writer.WriteNumber("stopped_at_requests", used)), partial: true, cancellationToken: cancellationToken)
            : await engine.UpsertDocumentAsync(Db, RequestBudgets, id, BuildObject(writer =>
            {
                writer.WriteString("user_id", userId);
                writer.WriteString("period", request.Period);
                writer.WriteString("plan_slug", account.Effective.Slug);
                writer.WriteString("subscription_id", account.Subscription.StripeSubscriptionId);
                writer.WriteString("stripe_customer", BudgetCustomer(account.Subscription));
                writer.WriteNumber("cap_cents", next.Cap);
                writer.WriteNumber("rate_cents", next.Rate);
                writer.WriteNumber("start_requests", next.Start);
                writer.WriteNumber("epoch_at", epoch.At);
                writer.WriteNumber("epoch_count", epoch.Count);
            }), cancellationToken);
        return saved switch
        {
            StoredDocument => next.Estimate(used)!,
            UniqueConstraintFailure => new BudgetRejected("This month already has a budget. Refresh the billing page."),
            ForeignKeyFailure fk => new BillingStorageError(fk.Detail),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask EndRequestBudgetAsync(AccountBilling previous, AccountBilling next, CancellationToken ct)
    {
        var sub = previous.Subscription;
        if (previous.Effective.Slug != "pro" || sub.StripeSubscriptionId is not { Length: > 0 }
            || (next.Effective.Slug == "pro" && next.Subscription.StripeSubscriptionId == sub.StripeSubscriptionId))
        {
            return;
        }

        var period = CurrentPeriod();
        var id = $"{sub.UserId}_{period}";
        var current = await engine.GetDocumentAsync(Db, RequestBudgets, id, cancellationToken: ct);
        if (current is not StoredDocument doc
            || OptionalString(doc.Data, "subscription_id") != sub.StripeSubscriptionId
            || OptionalLong(doc.Data, "stopped_at_requests").HasValue)
        {
            return;
        }

        var used = await SumAccountRequestsAsync(sub.UserId, period, ct);
        if (used is not long total)
        {
            return;
        }

        await engine.UpdateDocumentAsync(Db, RequestBudgets, id,
            BuildObject(writer => writer.WriteNumber("stopped_at_requests", total)), partial: true, cancellationToken: ct);
    }
}
