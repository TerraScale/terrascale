using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server.Features.Billing;

internal readonly record struct UsagePassComplete(int Posted, int Deferred);
internal readonly union UsagePassOutcome(UsagePassComplete, BillingStorageError);

public sealed partial class BillingStore
{
    private const int OutstandingLookbackMonths = 12;

    private readonly record struct MeterTotal(long Requests, long ByteHours, long Cents);
    private readonly union MeterTotalOutcome(MeterTotal, BillingStorageError);

    private sealed record UsagePeriod(string Subscription, string Plan, string Period, string? User, string? Customer);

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

    private async ValueTask<MeterTotalOutcome> ProTotalAsync(UsagePeriod source, SubscriptionInfo? subscription, DateTimeOffset month, CancellationToken ct)
    {
        if (source.User is not { } user || await GetPlanBySlugAsync("pro", ct) is not PlanInfo plan)
        {
            return new BillingStorageError("Pro usage owner or plan unavailable.");
        }

        var period = source.Period;
        var stored = await ProStorageHoursAsync(source.Subscription, period, ct);
        if (stored is not StorageHours byteHours)
        {
            return stored is BillingStorageError storageError ? storageError : new BillingStorageError("Storage meter unavailable.");
        }

        var budget = await ReadBudgetForSubscriptionAsync(user, period, plan, source.Subscription,
            config.PreviewUsageBilling ? "preview" : source.Customer, plan.PerMillionRequestsCents!.Value, subscription, ct);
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
            || !PaymentProviderIds.IsStripeSubscription(sub.StripeSubscriptionId)
            || previous.Effective.Slug != sub.PlanSlug
            || (next.Subscription.StripeSubscriptionId == sub.StripeSubscriptionId && next.Effective.Slug == sub.PlanSlug))
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        foreach (var month in new[] { now, now.AddMonths(-1) })
        {
            var source = new UsagePeriod(sub.StripeSubscriptionId, sub.PlanSlug, PeriodFor(month), sub.UserId, sub.StripeCustomerId);
            if (await CloseMonthAsync(source, month, ct, review: true) is { } error)
            {
                LogUsageReview(logger, UsageKey(sub.StripeSubscriptionId, PeriodFor(month), sub.PlanSlug), error.Message);
            }
        }
    }

    private async ValueTask<BillingStorageError?> CloseMonthAsync(UsagePeriod source, DateTimeOffset month, CancellationToken ct, bool review = false)
    {
        if (!PaymentProviderIds.IsStripeSubscription(source.Subscription))
        {
            return null;
        }

        var id = UsageKey(source.Subscription, source.Period, source.Plan);
        var prior = await ReadMeterAsync(id, ct);
        StoredDocument? priorReview = null;
        if (prior is StoredDocument existing)
        {
            if (review)
            {
                return OptionalString(existing.Data, "kind") == ModeKind("pending")
                    ? await MarkReviewAsync(id, "Subscription changed before settlement.", ct)
                    : null;
            }

            if (OptionalString(existing.Data, "kind") != ModeKind("review")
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

        SubscriptionInfo? activeSub = null;
        if (!review)
        {
            if (source.User is null)
            {
                var holder = await RowHolderAsync(source.Subscription, ct);
                if (holder is BillingStorageError lookup)
                {
                    return lookup;
                }

                if (holder is EventUser { UserId: { } owner })
                {
                    source = source with { User = owner };
                }
                else
                {
                    var subscription = await FindSubscriptionDocAsync("stripe_subscription_id", source.Subscription, ct);
                    if (subscription is BillingStorageError failure)
                    {
                        return failure;
                    }
                    if (subscription is StoredDocument doc)
                    {
                        source = source with { User = OptionalString(doc.Data, "user_id") };
                    }
                }
            }

            review = true;
            if (source.User is { } user)
            {
                var current = await ReadAccountBillingAsync(user, ct);
                if (current is BillingStorageError failure)
                {
                    return failure;
                }
                if (current is AccountBilling billing && billing.Subscription.StripeSubscriptionId == source.Subscription)
                {
                    activeSub = billing.Subscription;
                    source = source with { Customer = source.Customer ?? billing.Subscription.StripeCustomerId };
                    review = !EligibleUsage(billing) || billing.Subscription.Status != ActiveStatus
                        || billing.Subscription.PlanSlug != source.Plan
                        || (!config.PreviewUsageBilling && billing.Subscription.StripeCustomerId != source.Customer);
                }
            }

            if (priorReview is not null && review)
            {
                return null;
            }
        }

        var totals = source.Plan == "pro"
            ? await ProTotalAsync(source, activeSub, month, ct)
            : await EnterpriseTotalAsync(source.Subscription, month, ct);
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
            LogUsageReview(logger, id, "Subscription changed or inactive. Reconcile usage after the regional meters settle.");
        }
        return totals switch
        {
            MeterTotal { Cents: 0 } => null,
            MeterTotal amount when priorReview is not null => await UpdateMeterToPendingAsync(id, amount, ct),
            MeterTotal amount => await AddMeterAsync(id, BuildObject(writer =>
            {
                MeterFields(writer, source.Subscription, source.Period, review ? "review" : "pending", amount.Cents);
                writer.WriteString("user_id", source.User);
                writer.WriteString("customer_id", source.Customer);
                writer.WriteString("plan_slug", source.Plan);
                writer.WriteNumber("requests", amount.Requests);
                writer.WriteNumber("byte_hours", amount.ByteHours);
            }), ct),
            BillingStorageError failed => failed,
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

    private async ValueTask<BillingStorageError?> MarkReviewAsync(string id, string reason, CancellationToken ct)
    {
        LogUsageReview(logger, id, reason);
        return await engine.UpdateDocumentAsync(Db, StripeUsage, id,
            BuildObject(writer => writer.WriteString("kind", ModeKind("review"))), partial: true, cancellationToken: ct) switch
        {
            StoredDocument => null,
            UniqueConstraintFailure or ForeignKeyFailure or CollectionNotFound or DocumentNotFound
                or EngineValidationFailure or StorageFailure => new BillingStorageError("Unable to persist usage review."),
        };
    }

    private static bool TryMonth(string period, out DateTimeOffset month) =>
        DateTimeOffset.TryParseExact(period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out month);

    private async ValueTask<CountOutcome> CloseOutstandingAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoffTime = now.AddHours(-6);
        var cutoff = PeriodFor(cutoffTime);
        var floor = PeriodFor(cutoffTime.AddMonths(-OutstandingLookbackMonths));
        var periodFrom = new FilterNode(FilterOperator.Gte, "period", BuildElement(writer => writer.WriteStringValue(floor)));
        var periodBefore = new FilterNode(FilterOperator.Lt, "period", BuildElement(writer => writer.WriteStringValue(cutoff)));
        var closed = new FilterNode(FilterOperator.And, Children: [periodFrom, periodBefore]);
        var periods = new Dictionary<string, UsagePeriod>(StringComparer.Ordinal);
        var budgets = await ListAllDocsAsync(RequestBudgets, closed,
            ["subscription_id", "user_id", "stripe_customer", "period"], ct);
        if (budgets is not IReadOnlyList<StoredDocument> authorizations)
        {
            return new BillingStorageError("Unable to scan closed Pro budgets.");
        }

        foreach (var doc in authorizations)
        {
            if (OptionalString(doc.Data, "subscription_id") is { } subscription
                && PaymentProviderIds.IsStripeSubscription(subscription)
                && OptionalString(doc.Data, "period") is { } period
                && OptionalString(doc.Data, "user_id") is { } user
                && OptionalString(doc.Data, "stripe_customer") is { } customer
                && (customer == "preview") == config.PreviewUsageBilling)
            {
                periods[UsageKey(subscription, period, "pro")] = new(subscription, "pro", period, user, customer);
            }
        }

        var kinds = new FilterNode(FilterOperator.In, "kind", StringArray([ModeKind("requests"), ModeKind("storage"), ModeKind(ProStorageMeter)]));
        var positive = new FilterNode(FilterOperator.Gt, "quantity", BuildElement(writer => writer.WriteNumberValue(0)));
        var cursor = string.Empty;
        while (true)
        {
            var filter = new FilterNode(FilterOperator.And, Children: [periodFrom, periodBefore, kinds, positive, Gt("id", cursor)]);
            var page = await QueryPageAsync(StripeUsage, filter, [new SortSpec("id")],
                ["subscription_id", "period", "kind", "user_id", "customer_id"], ct);
            if (page is not IReadOnlyList<StoredDocument> meters)
            {
                return new BillingStorageError("Unable to scan closed usage meters.");
            }
            foreach (var doc in meters)
            {
                var subscription = OptionalString(doc.Data, "subscription_id");
                var period = OptionalString(doc.Data, "period");
                if (subscription is null || period is null || !PaymentProviderIds.IsStripeSubscription(subscription))
                {
                    continue;
                }

                var plan = OptionalString(doc.Data, "kind") == ModeKind(ProStorageMeter) ? "pro" : "enterprise";
                var key = UsageKey(subscription, period, plan);
                if (!periods.TryGetValue(key, out var source) || source.User is null)
                {
                    periods[key] = new(subscription, plan, period, OptionalString(doc.Data, "user_id"), OptionalString(doc.Data, "customer_id"));
                }
            }
            if (meters.Count < ScanPageSize)
            {
                break;
            }
            cursor = meters[^1].Id;
        }

        long failures = 0;
        foreach (var source in periods.Values.OrderBy(static value => value.Period, StringComparer.Ordinal))
        {
            if (!TryMonth(source.Period, out var month) || await CloseMonthAsync(source, month, ct) is not null)
            {
                failures++;
            }
        }
        return failures;
    }

    private string? CapsBlockedReason(AccountBilling account) =>
        account switch
        {
            { IsPlatformOwner: true } or { Effective.Slug: not "pro" } => null,
            _ when !config.AutomaticUsageBilling && !config.PreviewUsageBilling => "usage_billing_off",
            { SharedCustomer: true } => "billing_customer_shared",
            { LiveSubscriptions.Count: > 1 } => "multiple_subscriptions",
            { Subscription: { PlanSlug: "pro", StripeSubscriptionId.Length: > 0 } sub } when !PaymentProviderIds.IsStripeSubscription(sub.StripeSubscriptionId) => "payment_provider",
            { Subscription.Status: PastDueStatus } => "payment_past_due",
            _ when BudgetRate(account.Effective, account.Subscription, EligibleUsage(account)) == 0 => "subscription_inactive",
            _ => null,
        };

    private static bool EligibleUsage(AccountBilling account) =>
        !account.SharedCustomer && account.LiveSubscriptions.Count == 1
        && account.Subscription is { Status: ActiveStatus or PastDueStatus, StripeCustomerId.Length: > 0, StripeSubscriptionId.Length: > 0,
            PlanSlug: "pro" or "enterprise" } sub
        && PaymentProviderIds.IsStripeSubscription(sub.StripeSubscriptionId)
        && sub.PlanSlug == account.Effective.Slug;

    private static bool MeterableEnterprise(AccountBilling account) =>
        account.Effective.Slug == "enterprise"
        && account.Subscription is { PlanSlug: "enterprise", Status: ActiveStatus or PastDueStatus, StripeSubscriptionId.Length: > 0 } sub
        && PaymentProviderIds.IsStripeSubscription(sub.StripeSubscriptionId);

    internal async ValueTask<UsagePassOutcome> RunUsagePassAsync(StripeAdapter stripe, bool primary, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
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
            }
            else if (MeterableEnterprise(account))
            {
                if (await SampleStorageAsync(account.Subscription, now, primary, ct) is not null)
                {
                    failures++;
                }
            }
        }
        if (primary)
        {
            switch (await CloseOutstandingAsync(now, ct))
            {
                case long deferred:
                    failures += ToInt(deferred);
                    break;
                case BillingStorageError:
                    failures++;
                    break;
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
            if (string.CompareOrdinal(item.Period, PeriodFor(now.AddHours(-6))) >= 0)
            {
                continue;
            }
            var current = await GetAccountBillingAsync(item.User, provision: false, ct);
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
                if (await MarkReviewAsync(doc.Id, "Account or subscription changed.", ct) is not null)
                {
                    failures++;
                }
                continue;
            }
            switch (await stripe.PostUsageAsync(item, ct))
            {
                case UsagePosted postedItem:
                    if (await RecordItemAsync(doc.Id, postedItem.Item, ct) is { } reason)
                    {
                        LogUsageReview(logger, item.Key, reason);
                        failures++;
                    }
                    else
                    {
                        posted++;
                    }
                    break;
                case UsageReview decision:
                    if (await MarkReviewAsync(item.Key, decision.Reason, ct) is not null)
                    {
                        failures++;
                    }
                    break;
                case StripeApiFailure or StripeNotConfigured:
                    LogUsageReview(logger, item.Key, "Stripe request failed or unavailable.");
                    failures++;
                    break;
            }
        }
        return new UsagePassComplete(posted, failures);
    }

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
