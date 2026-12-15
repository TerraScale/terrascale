using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;

namespace TerraScale.Server.Features.Billing;

internal readonly record struct UsagePassComplete(int Posted, int Deferred);
internal readonly union UsagePassOutcome(UsagePassComplete, BillingStorageError);

public sealed partial class BillingStore
{
    private readonly record struct MeterTotal(long Requests, long ByteHours, long Cents);
    private readonly union MeterTotalOutcome(MeterTotal, BillingStorageError);

    private static long EnterpriseCents(long requests, long byteHours, DateTimeOffset month) =>
        (long)decimal.Round(requests * 65m / 1_000_000m +
            byteHours * 80m / (1_073_741_824m * 24 * DateTime.DaysInMonth(month.Year, month.Month)),
            0, MidpointRounding.AwayFromZero);

    private async ValueTask<MeterTotalOutcome> EnterpriseTotalAsync(string subscription, DateTimeOffset month, CancellationToken ct)
    {
        var period = PeriodFor(month);
        var traffic = await MeterSumAsync(subscription, period, "requests", ct);
        var storage = await MeterSumAsync(subscription, period, "storage", ct);
        return (traffic, storage) switch
        {
            (long requests, long hours) => new MeterTotal(requests, hours, EnterpriseCents(requests, hours, month)),
            (BillingStorageError error, _) => error,
            (_, BillingStorageError error) => error,
        };
    }

    private async ValueTask<MeterTotalOutcome> ProTotalAsync(AccountBilling account, DateTimeOffset month, CancellationToken ct)
    {
        var user = account.Subscription.UserId;
        var period = PeriodFor(month);
        var stored = await ProStorageHoursAsync(account.Subscription.StripeSubscriptionId!, period, ct);
        if (stored is not StorageHours byteHours)
        {
            return stored is BillingStorageError storageError ? storageError : new BillingStorageError("Storage meter unavailable.");
        }

        var budget = await ReadBudgetAsync(user, period, account.Effective, account.Subscription, ct, settlement: true);
        if (budget is not BudgetState state)
        {
            return budget is BillingStorageError budgetError ? budgetError : new BillingStorageError("Operation budget unavailable.");
        }

        var extra = 0L;
        var exact = StorageExactCents(byteHours.RatedByteHours, month);
        if (state.Cap > 0)
        {
            var counted = await SumAccountRequestsAsync(user, period, ct);
            if (counted is not long requests)
            {
                return counted is BillingStorageError countError ? countError : new BillingStorageError("Operation count unavailable.");
            }

            extra = state.Excess(requests);
            exact += state.Exact(requests);
        }

        return new MeterTotal(extra, byteHours.ByteHours, (long)decimal.Round(exact, 0, MidpointRounding.AwayFromZero));
    }

    private async ValueTask ReviewDepartingUsageAsync(AccountBilling previous, AccountBilling next, CancellationToken ct)
    {
        var sub = previous.Subscription;
        if ((!config.AutomaticUsageBilling && !config.PreviewUsageBilling)
            || sub is not { StripeSubscriptionId.Length: > 0, PlanSlug: "pro" or "enterprise", Status: ActiveStatus or PastDueStatus }
            || previous.Effective.Slug != sub.PlanSlug
            || (next.Subscription.StripeSubscriptionId == sub.StripeSubscriptionId && next.Effective.Slug == sub.PlanSlug))
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        foreach (var month in new[] { now, now.AddMonths(-1) })
        {
            if (await CloseMonthAsync(previous, month, ct, review: true) is { } error)
            {
                LogUsageReview(logger, UsageKey(sub.StripeSubscriptionId, PeriodFor(month), sub.PlanSlug), error.Message);
            }
        }
    }

    private async ValueTask<BillingStorageError?> CloseMonthAsync(AccountBilling account, DateTimeOffset month, CancellationToken ct, bool review = false)
    {
        var sub = account.Subscription;
        var period = PeriodFor(month);
        var id = UsageKey(sub.StripeSubscriptionId!, period, sub.PlanSlug);
        var prior = await ReadMeterAsync(id, ct);
        if (prior is StoredDocument)
        {
            return null;
        }
        if (prior is BillingStorageError error)
        {
            return error;
        }

        var totals = sub.PlanSlug == "pro"
            ? await ProTotalAsync(account, month, ct)
            : await EnterpriseTotalAsync(sub.StripeSubscriptionId!, month, ct);
        if (review && totals is MeterTotal { Cents: > 0 })
        {
            LogUsageReview(logger, id, "Subscription changed before settlement. Reconcile usage after the regional meters settle.");
        }
        return totals switch
        {
            MeterTotal { Cents: 0 } => null,
            MeterTotal amount => await AddMeterAsync(id, BuildObject(writer =>
            {
                MeterFields(writer, sub.StripeSubscriptionId!, period, review ? "review" : "pending", amount.Cents);
                writer.WriteString("user_id", sub.UserId);
                writer.WriteString("customer_id", sub.StripeCustomerId);
                writer.WriteString("plan_slug", sub.PlanSlug);
                writer.WriteNumber("requests", amount.Requests);
                writer.WriteNumber("byte_hours", amount.ByteHours);
            }), ct),
            BillingStorageError failure => failure,
        };
    }

    private static bool EligibleUsage(AccountBilling account) =>
        !account.SharedCustomer && account.LiveSubscriptions.Count == 1
        && account.Subscription is { Status: ActiveStatus or PastDueStatus, StripeCustomerId.Length: > 0, StripeSubscriptionId.Length: > 0,
            PlanSlug: "pro" or "enterprise" } sub && sub.PlanSlug == account.Effective.Slug;

    internal async ValueTask<UsagePassOutcome> RunUsagePassAsync(StripeAdapter stripe, bool primary, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var previous = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(-1);
        var close = primary && now >= previous.AddMonths(1).AddHours(6);
        var enterprise = await GetPlanBySlugAsync("enterprise", ct);
        if (enterprise is not PlanInfo plan)
        {
            return new BillingStorageError("Enterprise plan unavailable.");
        }
        var accounts = await ListAllDocsAsync(SubscriptionsCol, Eq("plan_id", plan.Id), ["user_id"], ct);
        if (accounts is not IReadOnlyList<StoredDocument> rows)
        {
            return new BillingStorageError("Unable to scan Enterprise accounts.");
        }

        var candidates = rows.Select(static doc => OptionalString(doc.Data, "user_id")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (close)
        {
            var consent = await ListAllDocsAsync(RequestBudgets, Eq("period", PeriodFor(previous)), ["user_id"], ct);
            if (consent is not IReadOnlyList<StoredDocument> budgets)
            {
                return new BillingStorageError("Unable to scan Pro budgets.");
            }
            candidates.UnionWith(budgets.Select(static doc => OptionalString(doc.Data, "user_id")).OfType<string>());
        }
        var storageGrants = await ListAllDocsAsync(StorageBudgets, Eq("plan_slug", "pro"), ["user_id"], ct);
        if (storageGrants is not IReadOnlyList<StoredDocument> grants)
        {
            return new BillingStorageError("Unable to scan Pro storage authorizations.");
        }
        candidates.UnionWith(grants.Select(static doc => OptionalString(doc.Data, "user_id")).OfType<string>());
        var failures = 0;
        foreach (var user in candidates)
        {
            var current = await ReadAccountBillingAsync(user, ct);
            if (current is not AccountBilling account || !EligibleUsage(account))
            {
                if (current is BillingStorageError)
                {
                    failures++;
                }
                continue;
            }
            if (account.Subscription.PlanSlug == "enterprise" && await SampleStorageAsync(account.Subscription, now, primary, ct) is not null)
            {
                failures++;
            }
            if (primary && account.Subscription is { PlanSlug: "pro", Status: ActiveStatus } && await SampleProStorageAsync(account, now, ct) is not null)
            {
                failures++;
            }
            if (close && account.Subscription.Status == ActiveStatus && await CloseMonthAsync(account, previous, ct) is not null)
            {
                failures++;
            }
        }
        if (!primary || !config.AutomaticUsageBilling)
        {
            return new UsagePassComplete(0, failures);
        }

        var pending = await ListAllDocsAsync(StripeUsage, Eq("kind", "pending"),
            ["subscription_id", "period", "quantity", "customer_id", "user_id", "plan_slug", "requests", "byte_hours"], ct);
        if (pending is not IReadOnlyList<StoredDocument> charges)
        {
            return new BillingStorageError("Unable to load pending usage.");
        }
        var posted = 0;
        foreach (var doc in charges)
        {
            var item = new UsageCharge(doc.Id, OptionalString(doc.Data, "subscription_id")!, OptionalString(doc.Data, "customer_id")!,
                OptionalString(doc.Data, "user_id")!, OptionalString(doc.Data, "plan_slug")!, OptionalString(doc.Data, "period")!,
                RequiredLong(doc.Data, "requests"), RequiredLong(doc.Data, "byte_hours"), RequiredLong(doc.Data, "quantity"), doc.CreatedAt);
            var current = await ReadAccountBillingAsync(item.User, ct);
            if (current is not AccountBilling account || !EligibleUsage(account) || account.Subscription.Status != ActiveStatus ||
                account.Subscription.StripeSubscriptionId != item.Subscription || account.Subscription.StripeCustomerId != item.Customer ||
                account.Subscription.PlanSlug != item.Plan || UsageKey(item.Subscription, item.Period, item.Plan) != item.Key)
            {
                LogUsageReview(logger, doc.Id, "Account or subscription changed.");
                failures++;
                continue;
            }
            var outcome = await stripe.PostUsageAsync(item, ct);
            var recorded = outcome switch
            {
                UsagePosted postedItem => await RecordItemAsync(doc.Id, postedItem.Item, ct),
                UsageReview review => review.Reason,
                StripeApiFailure => "Stripe request failed.",
                StripeNotConfigured => "Stripe unavailable.",
            };
            if (recorded is { } reason)
            {
                LogUsageReview(logger, item.Key, reason);
                failures++;
            }
            else
            {
                posted++;
            }
        }
        return new UsagePassComplete(posted, failures);
    }

    private async ValueTask<string?> RecordItemAsync(string id, string item, CancellationToken ct) =>
        await engine.UpdateDocumentAsync(Db, StripeUsage, id, BuildObject(writer =>
        {
            writer.WriteString("kind", "posted");
            writer.WriteString("invoice_item", item);
        }), partial: true, cancellationToken: ct) switch
        {
            StoredDocument => null,
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or DocumentNotFound
                or EngineValidationFailure or StorageFailure => "Could not persist Stripe receipt.",
        };

    [LoggerMessage(7950, LogLevel.Error, "Usage settlement {Key} deferred. {Reason}")]
    private static partial void LogUsageReview(ILogger logger, string key, string reason);
}
