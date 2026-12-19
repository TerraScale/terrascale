using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server.Features.Billing;

public readonly union StorageBudgetUpdateOutcome(StorageBudget, BudgetRejected, BillingStorageError);

public sealed partial class BillingStore
{
    private const string StorageBudgets = "storage_budgets";
    private const string ProStorageMeter = "pro_storage";
    private const long BytesPerGiB = 1_073_741_824L;

    private readonly record struct StorageGrant(int Rate, int ExtraGiB, long Included)
    {
        public long Limit => Included + ExtraGiB * BytesPerGiB;

        public long Billable(long storedBytes) => Math.Clamp(storedBytes - Included, 0, ExtraGiB * BytesPerGiB);
    }

    private readonly union StorageGrantOutcome(StorageGrant, BillingStorageError);

    private readonly record struct StorageHours(long ByteHours, long RatedByteHours);

    private readonly union StorageHoursOutcome(StorageHours, BillingStorageError);

    private readonly record struct StorageEpoch(long At, long Count);

    private static StorageEpoch CurrentStorageEpoch(SubscriptionInfo subscription)
    {
        var at = subscription.StorageBreaks.Count == 0 ? 0L : subscription.StorageBreaks.Max();
        return new StorageEpoch(at, BreaksSince(subscription, at));
    }

    private static long BreaksSince(SubscriptionInfo subscription, long at) =>
        subscription.StorageBreaks.LongCount(created => created >= at);

    private static int MaxExtraGiB(PlanInfo plan) =>
        plan is { MaxAuthorizedStorageBytes: { } max, Limits.MaxStorageBytes: > 0 and var included } && max > included
            ? (int)((max - included) / BytesPerGiB)
            : 0;

    private static int MinExtraGiB(long storedBytes, long included) =>
        storedBytes <= included ? 0 : (int)Math.Min(int.MaxValue, (storedBytes - included + BytesPerGiB - 1) / BytesPerGiB);

    private static decimal StorageExactCents(long ratedByteHours, DateTimeOffset month) =>
        ratedByteHours / (BytesPerGiB * 24m * DateTime.DaysInMonth(month.Year, month.Month));

    private async ValueTask<StorageHoursOutcome> ProStorageHoursAsync(string subscription, string period, CancellationToken ct)
    {
        var request = new AggregateRequest(
            Where: new FilterNode(FilterOperator.And, Children:
                [Eq("subscription_id", subscription), Eq("period", period), Eq("kind", ModeKind(ProStorageMeter))]),
            Metrics:
            [
                new AggregateMetric("hours", AggregateFunction.Sum, "quantity"),
                new AggregateMetric("rated", AggregateFunction.Sum, "rated_quantity"),
            ]);
        return await engine.AggregateAsync(Db, StripeUsage, request, ct) switch
        {
            AggregateResponse r => new StorageHours(AggregateLong(r, "hours"), AggregateLong(r, "rated")),
            CollectionNotFound => new StorageHours(0, 0),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private int StorageRate(PlanInfo plan, SubscriptionInfo subscription) =>
        (config.AutomaticUsageBilling || config.PreviewUsageBilling) && plan is { Slug: "pro", PerExtraGiBMonthCents: { } rate }
            && subscription is { PlanSlug: "pro", Status: ActiveStatus, StripeCustomerId.Length: > 0, StripeSubscriptionId.Length: > 0 }
            && PaymentProviderIds.IsStripeSubscription(subscription.StripeSubscriptionId)
            && MaxExtraGiB(plan) > 0
            ? rate
            : 0;

    private async ValueTask<StorageGrantOutcome> ReadStorageGrantAsync(
        string userId, PlanInfo plan, SubscriptionInfo subscription, CancellationToken cancellationToken)
    {
        var rate = StorageRate(plan, subscription);
        var included = plan.Limits.MaxStorageBytes;
        if (rate == 0)
        {
            return new StorageGrant(0, 0, included);
        }

        var result = await engine.GetDocumentAsync(Db, StorageBudgets, userId, cancellationToken: cancellationToken);
        return result switch
        {
            DocumentNotFound => new StorageGrant(rate, 0, included),
            StoredDocument doc when OptionalString(doc.Data, "plan_slug") == plan.Slug
                && OptionalString(doc.Data, "stripe_customer") == BudgetCustomer(subscription)
                && OptionalString(doc.Data, "subscription_id") == subscription.StripeSubscriptionId
                && OptionalLong(doc.Data, "rate_cents") == rate
                && OptionalLong(doc.Data, "epoch_at") is { } epochAt
                && OptionalLong(doc.Data, "epoch_count") == BreaksSince(subscription, epochAt)
                && OptionalLong(doc.Data, "extra_gib") is { } extra && extra >= 0 && extra <= MaxExtraGiB(plan) =>
                new StorageGrant(rate, (int)extra, included),
            StoredDocument => new StorageGrant(rate, 0, included),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<CountOutcome> StorageLimitAsync(
        string userId, PlanInfo plan, SubscriptionInfo subscription, CancellationToken cancellationToken) =>
        StorageRate(plan, subscription) == 0
            ? plan.Limits.MaxStorageBytes
            : await ReadStorageGrantAsync(userId, plan, subscription, cancellationToken) switch
            {
                StorageGrant grant => grant.Limit,
                BillingStorageError error => error,
            };

    private static StorageBudget BuildStorageBudget(
        PlanInfo plan, StorageGrant grant, long storedBytes, long reservedBytes, StorageHours billed, DateTimeOffset month) =>
        new(
            grant.Rate,
            grant.ExtraGiB,
            MinExtraGiB(storedBytes + reservedBytes, grant.Included),
            MaxExtraGiB(plan),
            grant.Included,
            grant.Limit,
            grant.Billable(storedBytes),
            billed.ByteHours,
            (int)decimal.Round(StorageExactCents(billed.RatedByteHours, month), 0, MidpointRounding.AwayFromZero),
            grant.ExtraGiB * grant.Rate);

    public async ValueTask<StorageBudgetUpdateOutcome> SetStorageBudgetAsync(
        string userId, SetStorageBudget request, CancellationToken cancellationToken)
    {
        if (request is null || request.ExtraGiB < 0)
        {
            return new BudgetRejected("Choose a whole number of extra GiB, or 0 to stop.");
        }

        await using var lease = await _budgetGates.AcquireAsync("storage:" + userId, cancellationToken);
        var account = await ReadAccountPlanAsync(userId, cancellationToken);
        return account switch
        {
            AccountPlan current when current.Effective.Slug == request.PlanSlug && request.RateCentsPerGiBMonth > 0
                && StorageRate(current.Effective, current.Subscription) == request.RateCentsPerGiBMonth =>
                await WriteStorageGrantAsync(userId, current, request, cancellationToken),
            AccountPlan { Effective.Slug: "free" or "hobby" } =>
                new BudgetRejected("Free and Hobby include a fixed amount of storage. Upgrade to Pro to authorize extra storage."),
            AccountPlan => new BudgetRejected("Extra storage is unavailable for this plan or subscription, or the rate has changed."),
            BillingStorageError error => error,
        };
    }

    private async ValueTask<StorageBudgetUpdateOutcome> WriteStorageGrantAsync(
        string userId, AccountPlan account, SetStorageBudget request, CancellationToken cancellationToken)
    {
        var max = MaxExtraGiB(account.Effective);
        if (request.ExtraGiB > max)
        {
            return new BudgetRejected(string.Create(CultureInfo.InvariantCulture,
                $"Choose 0 to {max} extra GiB. Pro storage cannot exceed {account.Effective.MaxAuthorizedStorageBytes / BytesPerGiB} GiB in total."));
        }

        var prior = await ReadStorageGrantAsync(userId, account.Effective, account.Subscription, cancellationToken);
        if (prior is not StorageGrant grant)
        {
            return prior is BillingStorageError priorError ? priorError : new BillingStorageError("Storage authorization unavailable.");
        }

        var measured = await WithMeasuredStorageAsync<StorageSumOutcome>(userId, static storage => storage, cancellationToken);
        if (measured is not StorageBreakdownBytes bytes)
        {
            return measured is BillingStorageError measureError ? measureError : new BillingStorageError("Storage measurement unavailable.");
        }

        var stored = bytes.Total;
        var reserved = ReservedBytes(userId);
        var floor = MinExtraGiB(stored + reserved, grant.Included);
        if (request.ExtraGiB < floor)
        {
            return new BudgetRejected(string.Create(CultureInfo.InvariantCulture,
                $"Your projects store more than the included {grant.Included / BytesPerGiB} GiB. Delete data before lowering extra storage below {floor} GiB. Your data is never deleted for you."));
        }

        var month = timeProvider.GetUtcNow();
        if (request.ExtraGiB != grant.ExtraGiB)
        {
            var epoch = CurrentStorageEpoch(account.Subscription);
            var saved = await engine.UpsertDocumentAsync(Db, StorageBudgets, userId, BuildObject(writer =>
            {
                writer.WriteString("user_id", userId);
                writer.WriteString("plan_slug", account.Effective.Slug);
                writer.WriteString("subscription_id", account.Subscription.StripeSubscriptionId);
                writer.WriteString("stripe_customer", BudgetCustomer(account.Subscription));
                writer.WriteNumber("rate_cents", grant.Rate);
                writer.WriteNumber("epoch_at", epoch.At);
                writer.WriteNumber("epoch_count", epoch.Count);
                writer.WriteNumber("extra_gib", request.ExtraGiB);
                writer.WriteNumber("previous_extra_gib", grant.ExtraGiB);
                writer.WriteNumber("updated_at", month.ToUnixTimeMilliseconds());
            }), cancellationToken);
            BillingStorageError? failure = saved switch
            {
                StoredDocument => null,
                UniqueConstraintFailure u => Failed(u),
                ForeignKeyFailure fk => new BillingStorageError(fk.Detail),
                CollectionNotFound nf => Failed(nf),
                DocumentNotFound nf => Failed(nf),
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
            if (failure is { } error)
            {
                return error;
            }

            _cache.InvalidateStorageQuota(userId);
            grant = grant with { ExtraGiB = request.ExtraGiB };
        }

        return await ProStorageHoursAsync(account.Subscription.StripeSubscriptionId!, PeriodFor(month), cancellationToken) switch
        {
            StorageHours hours => BuildStorageBudget(account.Effective, grant, stored, reserved, hours, month),
            BillingStorageError error => error,
        };
    }

    private async ValueTask<BillingStorageError?> SampleProStorageAsync(AccountBilling account, DateTimeOffset now, CancellationToken ct)
    {
        var sub = account.Subscription;
        var grant = await ReadStorageGrantAsync(sub.UserId, account.Effective, sub, ct);
        if (grant is BillingStorageError error)
        {
            return error;
        }
        if (grant is not StorageGrant { ExtraGiB: > 0 } active)
        {
            return null;
        }

        var period = PeriodFor(now);
        var id = UsageKey(sub.StripeSubscriptionId!, period, FormattableString.Invariant($"pro-storage-{now:ddHH}"));
        var prior = await ReadMeterAsync(id, ct);
        if (prior is StoredDocument)
        {
            return null;
        }
        if (prior is BillingStorageError priorError)
        {
            return priorError;
        }

        return await SumOwnerStorageBreakdownAsync(sub.UserId, ct) switch
        {
            StorageBreakdownBytes bytes when timeProvider.GetUtcNow().ToUnixTimeSeconds() / 3600 == now.ToUnixTimeSeconds() / 3600 =>
                await AddMeterAsync(id, BuildObject(writer =>
                {
                    var billable = active.Billable(bytes.Total);
                    MeterFields(writer, sub.StripeSubscriptionId!, period, ProStorageMeter, billable);
                    writer.WriteNumber("rate_cents", active.Rate);
                    writer.WriteNumber("rated_quantity", billable * active.Rate);
                    writer.WriteString("user_id", sub.UserId);
                }), ct),
            StorageBreakdownBytes => null,
            BillingStorageError failure => failure,
        };
    }

    private async ValueTask EndStorageGrantAsync(AccountBilling previous, AccountBilling next, CancellationToken ct)
    {
        var sub = previous.Subscription;
        if (previous.Effective.Slug != "pro" || sub.StripeSubscriptionId is not { Length: > 0 }
            || (next.Effective.Slug == "pro" && next.Subscription.StripeSubscriptionId == sub.StripeSubscriptionId))
        {
            return;
        }

        var current = await engine.GetDocumentAsync(Db, StorageBudgets, sub.UserId, cancellationToken: ct);
        if (current is not StoredDocument doc || OptionalLong(doc.Data, "extra_gib") is not > 0)
        {
            return;
        }

        var ended = await engine.UpdateDocumentAsync(Db, StorageBudgets, sub.UserId, BuildObject(writer =>
        {
            writer.WriteNumber("extra_gib", 0);
            writer.WriteNumber("previous_extra_gib", RequiredLong(doc.Data, "extra_gib"));
            writer.WriteNumber("updated_at", timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        }), partial: true, cancellationToken: ct);
        if (ended is not StoredDocument)
        {
            LogStorageGrantNotEnded(logger, sub.UserId);
        }
        _cache.InvalidateStorageQuota(sub.UserId);
    }

    [LoggerMessage(7954, LogLevel.Warning, "Extra storage authorization for {UserId} could not be cleared after a plan change. It no longer applies, because authorization is tied to the plan history it was given under.")]
    private static partial void LogStorageGrantNotEnded(ILogger logger, string userId);
}
