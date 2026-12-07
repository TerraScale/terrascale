using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed record AccountBilling(
    SubscriptionInfo Subscription,
    PlanInfo Effective,
    bool BlocksCheckout,
    IReadOnlyList<string> LiveSubscriptionIds);

public readonly union AccountBillingOutcome(AccountBilling, BillingNotFound, BillingStorageError);

public sealed partial class BillingStore
{
    public static readonly TimeSpan PeriodGrace = TimeSpan.FromDays(4);

    private const string StripeSubscriptionsCol = "stripe_subscriptions";
    private const string SubscriptionCreatedField = "subscription_created";
    private const string DuplicateLoggedField = "duplicate_logged_with";
    private const string PausedStripeStatus = "paused";
    private const string IncompleteExpiredStripeStatus = "incomplete_expired";
    private const int MaxAccountSubscriptions = 100;

    private sealed record SubscriptionState(
        string SubscriptionId,
        string? UserId,
        string? CustomerId,
        PlanInfo? Plan,
        string Status,
        DateTimeOffset? PeriodEnd,
        bool CancelAtPeriodEnd,
        long Created,
        long LastEventCreated,
        string? LastEventId,
        string? LastEventType,
        string? DuplicateLoggedWith,
        bool Legacy);

    private sealed record AccountSources(StoredDocument? Account, IReadOnlyList<SubscriptionState> Subscriptions);

    private readonly union AccountSourcesOutcome(AccountSources, BillingStorageError);

    private readonly record struct Derived(SubscriptionState? Effective, SubscriptionState? Shown, IReadOnlyList<SubscriptionState> Granting, IReadOnlyList<SubscriptionState> All);

    public async ValueTask<AccountBillingOutcome> GetAccountBillingAsync(string userId, bool provision, CancellationToken cancellationToken)
    {
        var account = provision
            ? await EnsureSubscriptionDocAsync(userId, cancellationToken)
            : await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await ToAccountBillingAsync(userId, doc, cancellationToken),
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };
    }

    private readonly record struct AccountView(AccountBilling Billing, PlanInfo ShownPlan);

    private readonly union AccountViewOutcome(AccountView, BillingStorageError);

    private async ValueTask<AccountBillingOutcome> ReadAccountBillingAsync(string userId, CancellationToken cancellationToken)
    {
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await ToAccountBillingAsync(userId, doc, cancellationToken),
            BillingNotFound => await ToAccountBillingAsync(userId, null, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountBillingOutcome> ToAccountBillingAsync(string userId, StoredDocument? account, CancellationToken cancellationToken)
    {
        var sources = await ReadAccountSourcesAsync(userId, account, cancellationToken);
        var view = sources switch
        {
            AccountSources found => await ViewAsync(userId, found.Account, Derive(found), cancellationToken),
            BillingStorageError s => s,
        };
        return view switch
        {
            AccountView ready => ready.Billing,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountViewOutcome> ViewAsync(string userId, StoredDocument? account, Derived derived, CancellationToken cancellationToken)
    {
        if (derived.Effective is { Plan: { } paid } effective)
        {
            return new AccountView(Describe(userId, account, derived, Show(userId, account, effective, paid), paid), paid);
        }

        var free = await GetPlanBySlugAsync(FreePlanSlug, cancellationToken);
        return free switch
        {
            PlanInfo plan when derived.Shown is { Plan: { } shownPlan } shown =>
                new AccountView(Describe(userId, account, derived, Show(userId, account, shown, shownPlan), plan), shownPlan),
            PlanInfo plan => new AccountView(Describe(userId, account, derived, FreeInfo(userId, account, plan), plan), plan),
            BillingNotFound => new BillingStorageError("Default free plan is missing."),
            BillingStorageError s => s,
        };
    }

    private AccountBilling Describe(string userId, StoredDocument? account, Derived derived, SubscriptionInfo shown, PlanInfo effective)
    {
        var now = timeProvider.GetUtcNow();
        return new AccountBilling(
            shown with { StripeCustomerId = CustomerOf(account, derived.All) ?? shown.StripeCustomerId, UserId = userId },
            effective,
            derived.All.Any(state => state.Plan is not null && BlocksCheckout(state.Status) && !Lapsed(state, now)),
            [.. derived.All.Where(state => !IsTerminalStatus(state.Status) && !Lapsed(state, now)).Select(static state => state.SubscriptionId)]);
    }

    private static SubscriptionInfo Show(string userId, StoredDocument? account, SubscriptionState state, PlanInfo plan) =>
        new(
            account?.Id ?? string.Empty,
            userId,
            plan.Slug,
            plan.Name,
            MapStripeStatus(state.Status),
            state.CustomerId,
            state.SubscriptionId,
            state.PeriodEnd,
            state.CancelAtPeriodEnd,
            plan.Limits);

    private static SubscriptionInfo FreeInfo(string userId, StoredDocument? account, PlanInfo free) =>
        new(account?.Id ?? string.Empty, userId, free.Slug, free.Name, ActiveStatus, null, null, null, false, free.Limits);

    private static string? CustomerOf(StoredDocument? account, IReadOnlyList<SubscriptionState> states) =>
        (account is { } doc ? OptionalString(doc.Data, "stripe_customer_id") : null)
        ?? states.Select(static state => state.CustomerId).FirstOrDefault(static id => id is not null);

    private async ValueTask<AccountSourcesOutcome> ReadAccountSourcesAsync(string userId, StoredDocument? account, CancellationToken cancellationToken)
    {
        var customerId = account is { } doc ? OptionalString(doc.Data, "stripe_customer_id") : null;
        var owned = customerId is { } customer
            ? new FilterNode(FilterOperator.Or, Children: [Eq("user_id", userId), Eq("stripe_customer_id", customer)])
            : Eq("user_id", userId);
        var res = await engine.QueryAsync(
            Db,
            StripeSubscriptionsCol,
            new QueryRequest(
                Where: owned,
                Sort: [new SortSpec(SubscriptionCreatedField)],
                Include: [new IncludeSpec("plan_id", As: PlanIncludeName)],
                Limit: MaxAccountSubscriptions,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new AccountSources(account, [.. r.Items.Select(static item => StateFromDocument(item, IncludedPlanOrNull(item)))]),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private Derived Derive(AccountSources sources) =>
        Derive(Merge(sources.Account is { } account ? LegacyState(account) : null, sources.Subscriptions));

    private Derived Derive(IReadOnlyList<SubscriptionState> states)
    {
        var now = timeProvider.GetUtcNow();
        var ordered = states.OrderBy(static state => state.Created).ThenBy(static state => state.SubscriptionId, StringComparer.Ordinal).ToArray();
        var granting = ordered.Where(state => state.Plan is not null && GrantsPaidPlan(MapStripeStatus(state.Status)) && !Lapsed(state, now)).ToArray();
        var shown = granting.FirstOrDefault()
            ?? ordered.FirstOrDefault(state => state.Plan is not null && MapStripeStatus(state.Status) == PastDueStatus && !Lapsed(state, now));
        return new Derived(granting.FirstOrDefault(), shown, granting, ordered);
    }

    private static List<SubscriptionState> Merge(SubscriptionState? legacy, IReadOnlyList<SubscriptionState> own)
    {
        var merged = own.ToList();
        if (legacy is null)
        {
            return merged;
        }

        var index = merged.FindIndex(state => state.SubscriptionId == legacy.SubscriptionId);
        if (index < 0)
        {
            merged.Add(legacy);
        }
        else if (legacy.LastEventCreated > merged[index].LastEventCreated)
        {
            merged[index] = legacy with { Created = merged[index].Created, DuplicateLoggedWith = merged[index].DuplicateLoggedWith };
        }

        return merged;
    }

    private static SubscriptionState? LegacyState(StoredDocument account) =>
        OptionalString(account.Data, "stripe_subscription_id") is { Length: > 0 } subscriptionId
            ? new SubscriptionState(
                subscriptionId,
                RequiredString(account.Data, "user_id"),
                OptionalString(account.Data, "stripe_customer_id"),
                IncludedPlanOrNull(account),
                RequiredString(account.Data, "status"),
                OptionalDate(account.Data, "current_period_end"),
                RequiredBool(account.Data, "cancel_at_period_end"),
                0,
                OptionalLong(account.Data, LastEventCreatedField) ?? 0,
                OptionalString(account.Data, LastEventIdField),
                OptionalString(account.Data, LastEventTypeField),
                null,
                Legacy: true)
            : null;

    private static SubscriptionState StateFromDocument(StoredDocument doc, PlanInfo? plan) =>
        new(
            RequiredString(doc.Data, "stripe_subscription_id"),
            OptionalString(doc.Data, "user_id"),
            OptionalString(doc.Data, "stripe_customer_id"),
            plan,
            RequiredString(doc.Data, "status"),
            OptionalDate(doc.Data, "current_period_end"),
            RequiredBool(doc.Data, "cancel_at_period_end"),
            RequiredLong(doc.Data, SubscriptionCreatedField),
            RequiredLong(doc.Data, LastEventCreatedField),
            OptionalString(doc.Data, LastEventIdField),
            OptionalString(doc.Data, LastEventTypeField),
            OptionalString(doc.Data, DuplicateLoggedField),
            Legacy: false);

    private static PlanInfo? IncludedPlanOrNull(StoredDocument doc) =>
        doc.Data.TryGetValue(PlanIncludeName, out var element) && element.ValueKind == JsonValueKind.Object
            ? IncludedPlan(doc)
            : null;

    private static bool Lapsed(SubscriptionState state, DateTimeOffset now) =>
        !state.Legacy && state.PeriodEnd is { } end && now > end + PeriodGrace;

    private static bool BlocksCheckout(string status) =>
        status is ActiveStatus or TrialingStatus or PastDueStatus or PausedStripeStatus or IncompleteStatus;

    private static bool IsTerminalStatus(string status) =>
        status is CanceledStatus or IncompleteExpiredStripeStatus;

    private static string StripeSubscriptionDocId(string subscriptionId) =>
        Identifiers.IsValidDocumentId(subscriptionId)
            ? subscriptionId
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subscriptionId)))[..32];
}
