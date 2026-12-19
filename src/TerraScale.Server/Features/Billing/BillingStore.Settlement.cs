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
        var requestKind = ModeKind("requests");
        var storageKind = ModeKind("storage");
        var request = new AggregateRequest(
            Where: new FilterNode(
                FilterOperator.And,
                Children:
                [
                    Eq("subscription_id", subscription),
                    Eq("period", period),
                    new FilterNode(FilterOperator.In, "kind", StringArray([requestKind, storageKind])),
                ]),
            GroupBy: ["kind"],
            Metrics: [new AggregateMetric("total", AggregateFunction.Sum, "quantity")]);
        return await engine.AggregateAsync(Db, StripeUsage, request, ct) switch
        {
            AggregateResponse agg => SumEnterpriseKinds(agg, requestKind, storageKind, month),
            CollectionNotFound => new MeterTotal(0, 0, 0),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static MeterTotal SumEnterpriseKinds(AggregateResponse agg, string requestKind, string storageKind, DateTimeOffset month)
    {
        var requests = 0L;
        var hours = 0L;
        for (var i = 0; i < agg.Rows.Count; i++)
        {
            var row = agg.Rows[i];
            var kind = OptionalString(row, "kind");
            var total = OptionalLong(row, "total") ?? 0L;
            if (kind == requestKind)
            {
                requests += total;
            }
            else if (kind == storageKind)
            {
                hours += total;
            }
        }

        return new MeterTotal(requests, hours, EnterpriseCents(requests, hours, month));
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

        var budget = await ReadBudgetAsync(user, period, account.Effective, account.Subscription, EligibleUsage(account), settlement: true, ct);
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
            if (await CloseMonthAsync(previous, month, review: true, ct) is { } error)
            {
                LogUsageReview(logger, UsageKey(sub.StripeSubscriptionId, PeriodFor(month), sub.PlanSlug), error.Message);
            }
        }
    }

    private async ValueTask<BillingStorageError?> CloseMonthAsync(AccountBilling account, DateTimeOffset month, bool review, CancellationToken ct)
    {
        var sub = account.Subscription;
        var period = PeriodFor(month);
        var id = UsageKey(sub.StripeSubscriptionId!, period, sub.PlanSlug);
        var prior = await ReadMeterAsync(id, ct);
        StoredDocument? priorReview = null;
        if (prior is StoredDocument existing)
        {
            if (review
                || OptionalString(existing.Data, "kind") != ModeKind("review")
                || OptionalString(existing.Data, "invoice_item") is { Length: > 0 }
                || timeProvider.GetUtcNow() - existing.CreatedAt >= TimeSpan.FromHours(23))
            {
                return null;
            }
            priorReview = existing;
        }
        if (prior is BillingStorageError error)
        {
            return error;
        }

        var totals = sub.PlanSlug == "pro"
            ? await ProTotalAsync(account, month, ct)
            : await EnterpriseTotalAsync(sub.StripeSubscriptionId!, month, ct);
        if (priorReview is not null && totals is MeterTotal recomputed)
        {
            var existingCents = OptionalLong(priorReview.Data, "quantity") ?? 0;
            var existingRequests = OptionalLong(priorReview.Data, "requests") ?? 0;
            var existingByteHours = OptionalLong(priorReview.Data, "byte_hours") ?? 0;
            totals = new MeterTotal(
                Math.Max(existingRequests, recomputed.Requests),
                Math.Max(existingByteHours, recomputed.ByteHours),
                Math.Max(existingCents, recomputed.Cents));
        }

        if (review && totals is MeterTotal { Cents: > 0 })
        {
            LogUsageReview(logger, id, "Subscription changed before settlement. Reconcile usage after the regional meters settle.");
        }
        return totals switch
        {
            MeterTotal { Cents: 0 } => null,
            MeterTotal amount when priorReview is not null => await UpdateMeterToPendingAsync(id, amount, ct),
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

    private async ValueTask<BillingStorageError?> UpdateMeterToPendingAsync(string id, MeterTotal amount, CancellationToken ct) =>
        await engine.UpdateDocumentAsync(Db, StripeUsage, id, BuildObject(writer =>
        {
            writer.WriteString("kind", ModeKind("pending"));
            writer.WriteNumber("quantity", amount.Cents);
            writer.WriteNumber("requests", amount.Requests);
            writer.WriteNumber("byte_hours", amount.ByteHours);
        }), partial: true, cancellationToken: ct) switch
        {
            StoredDocument => null,
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            UniqueConstraintFailure u => Failed(u),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };

    private static bool EligibleUsage(AccountBilling account) =>
        !account.SharedCustomer && account.LiveSubscriptions.Count == 1
        && account.Subscription is { Status: ActiveStatus or PastDueStatus, StripeCustomerId.Length: > 0, StripeSubscriptionId.Length: > 0,
            PlanSlug: "pro" or "enterprise" } sub && sub.PlanSlug == account.Effective.Slug;

    private static bool MeterableEnterprise(AccountBilling account) =>
        account.Effective.Slug == "enterprise"
        && account.Subscription is { PlanSlug: "enterprise", Status: ActiveStatus or PastDueStatus, StripeSubscriptionId.Length: > 0 };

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
            if (current is not AccountBilling account)
            {
                if (current is BillingStorageError)
                {
                    failures++;
                }
                continue;
            }

            if (EligibleUsage(account))
            {
                if (account.Subscription.PlanSlug == "enterprise" && await SampleStorageAsync(account.Subscription, now, primary, ct) is not null)
                {
                    failures++;
                }
                if (primary && account.Subscription is { PlanSlug: "pro", Status: ActiveStatus } && await SampleProStorageAsync(account, now, ct) is not null)
                {
                    failures++;
                }
                if (close && account.Subscription.Status == ActiveStatus && await CloseMonthAsync(account, previous, review: false, ct) is not null)
                {
                    failures++;
                }
            }
            else if (MeterableEnterprise(account))
            {
                if (await SampleStorageAsync(account.Subscription, now, primary, ct) is not null)
                {
                    failures++;
                }
                if (close && await CloseMonthAsync(account, previous, review: true, ct) is not null)
                {
                    failures++;
                }
            }
            else if (close && account.LiveSubscriptions.Count > 1
                && account.Subscription is { PlanSlug: "pro", Status: ActiveStatus or PastDueStatus, StripeSubscriptionId.Length: > 0 }
                && await CloseMonthAsync(account, previous, review: true, ct) is not null)
            {
                failures++;
            }
        }
        if (!primary || !config.AutomaticUsageBilling)
        {
            return new UsagePassComplete(0, failures);
        }

        var pending = await ListAllDocsAsync(StripeUsage, Eq("kind", ModeKind("pending")),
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
            if (current is BillingStorageError)
            {
                LogUsageReview(logger, doc.Id, "Account billing lookup failed.");
                failures++;
                continue;
            }
            if (current is AccountBilling { Subscription.Status: PastDueStatus } dueAccount
                && EligibleUsage(dueAccount)
                && dueAccount.Subscription.StripeSubscriptionId == item.Subscription
                && dueAccount.Subscription.StripeCustomerId == item.Customer
                && dueAccount.Subscription.PlanSlug == item.Plan
                && UsageKey(item.Subscription, item.Period, item.Plan) == item.Key
                && timeProvider.GetUtcNow() - item.Created < TimeSpan.FromHours(23))
            {
                LogUsageReview(logger, doc.Id, "Account is past due; holding invoice item during retry window.");
                failures++;
                continue;
            }
            if (current is not AccountBilling account || !EligibleUsage(account) || account.Subscription.Status != ActiveStatus ||
                account.Subscription.StripeSubscriptionId != item.Subscription || account.Subscription.StripeCustomerId != item.Customer ||
                account.Subscription.PlanSlug != item.Plan || UsageKey(item.Subscription, item.Period, item.Plan) != item.Key)
            {
                await MarkUsageReviewAsync(doc.Id, ct);
                LogUsageReview(logger, doc.Id, "Account or subscription changed.");
                failures++;
                continue;
            }
            var outcome = await stripe.PostUsageAsync(item, ct);
            var recorded = outcome switch
            {
                UsagePosted postedItem => await RecordItemAsync(doc.Id, postedItem.Item, ct),
                UsageReview reviewOutcome => await MarkReviewReasonAsync(doc.Id, reviewOutcome.Reason, ct),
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

    private async ValueTask<string> MarkReviewReasonAsync(string id, string reason, CancellationToken ct)
    {
        await MarkUsageReviewAsync(id, ct);
        return reason;
    }

    private async ValueTask MarkUsageReviewAsync(string id, CancellationToken ct) =>
        await engine.UpdateDocumentAsync(Db, StripeUsage, id, BuildObject(writer => writer.WriteString("kind", ModeKind("review"))), partial: true, cancellationToken: ct);

    private async ValueTask<string?> RecordItemAsync(string id, string item, CancellationToken ct) =>
        await engine.UpdateDocumentAsync(Db, StripeUsage, id, BuildObject(writer =>
        {
            writer.WriteString("kind", ModeKind("posted"));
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
