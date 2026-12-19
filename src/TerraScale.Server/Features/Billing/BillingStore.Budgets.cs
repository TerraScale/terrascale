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

        var limit = plan.Limits.MaxMonthlyRequests;
        return used >= limit ? 100 : used * 10m >= limit * 9m ? 90 : used * 10m >= limit * 8m ? 80 : null;
    }

    private string? BudgetCustomer(SubscriptionInfo subscription) =>
        config.PreviewUsageBilling ? "preview" : subscription.StripeCustomerId;

    private int BudgetRate(PlanInfo plan, SubscriptionInfo subscription, bool settlement = false) =>
        (config.AutomaticUsageBilling || config.PreviewUsageBilling) && plan is { Slug: "pro", PerMillionRequestsCents: { } rate }
            && subscription is { PlanSlug: "pro", StripeCustomerId.Length: > 0, StripeSubscriptionId.Length: > 0 }
            && PaymentProviderIds.IsStripeSubscription(subscription.StripeSubscriptionId)
            && (subscription.Status == ActiveStatus || (settlement && subscription.Status == PastDueStatus))
            ? rate
            : 0;

    private async ValueTask<BudgetReadOutcome> ReadBudgetAsync(
        string userId, string period, PlanInfo plan, SubscriptionInfo subscription, CancellationToken cancellationToken, bool settlement = false)
    {
        var rate = BudgetRate(plan, subscription, settlement);
        var included = plan.Limits.MaxMonthlyRequests;
        var inactive = new BudgetState(0, 0, included, included, null);
        if (rate == 0)
        {
            return inactive;
        }

        var result = await engine.GetDocumentAsync(Db, RequestBudgets, $"{userId}_{period}", cancellationToken: cancellationToken);
        return result switch
        {
            DocumentNotFound => new BudgetState(rate, 0, included, included, null),
            StoredDocument doc when OptionalString(doc.Data, "plan_slug") == plan.Slug
                && OptionalString(doc.Data, "stripe_customer") == BudgetCustomer(subscription)
                && OptionalString(doc.Data, "subscription_id") == subscription.StripeSubscriptionId
                && OptionalLong(doc.Data, "rate_cents") == rate
                && OptionalLong(doc.Data, "cap_cents") is > 0 and <= MaximumBudgetCents
                && OptionalLong(doc.Data, "start_requests") >= included => new BudgetState(
                    rate, (int)RequiredLong(doc.Data, "cap_cents"), included,
                    RequiredLong(doc.Data, "start_requests"), OptionalLong(doc.Data, "stopped_at_requests")),
            StoredDocument => inactive,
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
        if (BudgetRate(plan, billing.Subscription) > 0)
        {
            limit = await ReadBudgetAsync(userId, period, plan, billing.Subscription, cancellationToken) switch
            {
                BudgetState state => state.Limit,
                BillingStorageError => limit,
            };
        }
        return Evaluate(MonthlyRequestsResource, plan, limit, used);
    }

    public async ValueTask<BudgetUpdateOutcome> SetBudgetAsync(string userId, SetRequestBudget request, CancellationToken cancellationToken)
    {
        if (request is null || request.CapCents is < 0 or > MaximumBudgetCents || request.Period != CurrentPeriod())
        {
            return new BudgetRejected("Choose a budget of $0 to $1,000 for the current UTC month.");
        }

        await using var lease = await _budgetGates.AcquireAsync(userId, cancellationToken);
        var account = await ReadAccountPlanAsync(userId, cancellationToken);
        return account switch
        {
            AccountPlan current when current.Effective.Slug == request.PlanSlug &&
                request.RateCentsPerMillion > 0 && BudgetRate(current.Effective, current.Subscription) == request.RateCentsPerMillion =>
                await WriteBudgetAsync(userId, current, request, cancellationToken),
            AccountPlan { Effective.Slug: "hobby" } => new BudgetRejected("Hobby has a fixed database operation allowance. Upgrade to Pro for extra operations."),
            AccountPlan => new BudgetRejected("Request overages are unavailable for this plan or the rate has changed."),
            BillingStorageError error => error,
        };
    }

    private async ValueTask<BudgetUpdateOutcome> WriteBudgetAsync(
        string userId, AccountPlan account, SetRequestBudget request, CancellationToken cancellationToken)
    {
        var prior = await ReadBudgetAsync(userId, request.Period, account.Effective, account.Subscription, cancellationToken);
        return prior switch
        {
            BudgetState state when state.Rate == 0 || state.Stopped.HasValue ||
                (state.Cap > 0 && request.CapCents > 0 && state.Cap != request.CapCents) =>
                new BudgetRejected("Only one budget can be authorized in a UTC month. You can stop it at any time."),
            BudgetState state => await SumAccountRequestsAsync(userId, request.Period, cancellationToken) switch
            {
                long used => await SaveBudgetAsync(userId, account, request, state, used, cancellationToken),
                BillingStorageError failure => failure,
            },
            BillingStorageError error => error,
        };
    }

    private async ValueTask<BudgetUpdateOutcome> SaveBudgetAsync(
        string userId, AccountPlan account, SetRequestBudget request, BudgetState state, long used, CancellationToken cancellationToken)
    {
        if (request.Period != CurrentPeriod())
        {
            return new BudgetRejected("The billing month changed. Refresh usage before setting a budget.");
        }

        if (state.Cap == request.CapCents)
        {
            return state.Estimate(used)!;
        }

        var id = $"{userId}_{request.Period}";
        var next = state.Cap > 0
            ? state with { Stopped = used }
            : state with { Cap = request.CapCents, Start = Math.Max(used, state.Included) };
        var saved = state.Cap > 0
            ? await engine.UpdateDocumentAsync(Db, RequestBudgets, id,
                BuildObject(writer => writer.WriteNumber("stopped_at_requests", used)), partial: true, cancellationToken: cancellationToken)
            : await engine.InsertDocumentAsync(Db, RequestBudgets, BuildObject(writer =>
            {
                writer.WriteString("user_id", userId);
                writer.WriteString("period", request.Period);
                writer.WriteString("plan_slug", account.Effective.Slug);
                writer.WriteString("subscription_id", account.Subscription.StripeSubscriptionId);
                writer.WriteString("stripe_customer", BudgetCustomer(account.Subscription));
                writer.WriteNumber("cap_cents", next.Cap);
                writer.WriteNumber("rate_cents", next.Rate);
                writer.WriteNumber("start_requests", next.Start);
            }), id, cancellationToken);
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
}
