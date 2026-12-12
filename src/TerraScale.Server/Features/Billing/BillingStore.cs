using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct BillingNotFound(string Message);

public readonly record struct BillingStorageError(string Message);

public readonly record struct DuplicatePaidSubscriptions(string UserId, string KeptSubscriptionId, string DuplicateSubscriptionId);

public readonly record struct UnrecognizedSubscriptionPlan(string SubscriptionId, string Reference);

public readonly record struct UnattributedSubscriptionEvent(string SubscriptionId, string CustomerId);

public readonly record struct SubscriptionOfMissingAccount(string UserId, string SubscriptionId, string? CustomerId, string? Status);

public readonly union SubscriptionNotice(DuplicatePaidSubscriptions, UnrecognizedSubscriptionPlan, UnattributedSubscriptionEvent, SubscriptionOfMissingAccount);

public readonly record struct WebhookApplied(string EventId, string EventType, BillingTransition? Transition, IReadOnlyList<SubscriptionNotice> Notices);

public readonly record struct WebhookAlreadyProcessed(string EventId, string EventType, IReadOnlyList<SubscriptionNotice> Notices);

public readonly union PlanListOutcome(IReadOnlyList<PlanInfo>, BillingStorageError);

public readonly union PlanLookupOutcome(PlanInfo, BillingNotFound, BillingStorageError);

public readonly union SubscriptionOutcome(SubscriptionInfo, BillingNotFound, BillingStorageError);

public readonly union WebhookProcessOutcome(WebhookApplied, WebhookAlreadyProcessed, BillingStorageError);

public readonly union ProjectUsageOutcome(ProjectUsageResponse, BillingStorageError);

public sealed partial class BillingStore(
    DocumentEngine engine,
    FileCatalogStore fileCatalog,
    StorageMeter storageMeter,
    SystemStore systemStore,
    ServerConfig config,
    TimeProvider timeProvider,
    ILogger<BillingStore> logger)
{
    private const int ScanPageSize = 1000;
    private const string Db = SystemStore.SystemDb;
    private const string UsersCol = "users";
    private const string ProjectsCol = "projects";
    private const string ApiKeysCol = "api_keys";
    private const string DatabasesCol = "databases";
    private const string PlansCol = "plans";
    private const string SubscriptionsCol = "subscriptions";
    private const string BillingEventsCol = "billing_events";
    private const string FreePlanSlug = "free";
    private const string ActiveStatus = "active";
    private const string TrialingStatus = "trialing";
    private const string PastDueStatus = "past_due";
    private const string UnpaidStatus = "unpaid";
    private const string CanceledStatus = "canceled";
    private const string IncompleteStatus = "incomplete";
    private const string CheckoutCompletedEvent = "checkout.session.completed";
    private const string CheckoutAsyncPaymentSucceededEvent = "checkout.session.async_payment_succeeded";
    private const string PaidPaymentStatus = "paid";
    private const string SubscriptionCreatedEvent = "customer.subscription.created";
    private const string SubscriptionUpdatedEvent = "customer.subscription.updated";
    private const string SubscriptionDeletedEvent = "customer.subscription.deleted";
    private const string PaymentFailedEvent = "invoice.payment_failed";
    private const string InvoicePaidEvent = "invoice.paid";
    private const string InvoicePaymentSucceededEvent = "invoice.payment_succeeded";

    private readonly union DocumentsOutcome(IReadOnlyList<StoredDocument>, BillingStorageError);

    private readonly union SubscriptionDocOutcome(StoredDocument, BillingNotFound, BillingStorageError);

    private readonly BillingStorageCache _cache = new(engine, timeProvider);

    public async ValueTask<PlanListOutcome> ListPlansAsync(CancellationToken cancellationToken)
    {
        if (_cache.FindPlans(out var epoch) is { } cached)
        {
            return (PlanListOutcome)cached;
        }

        var res = await engine.QueryAsync(
            Db,
            PlansCol,
            new QueryRequest(Sort: [new SortSpec("monthly_price_cents")], Limit: 100, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (PlanListOutcome)_cache.RememberPlans(r.Items.Select(PlanFromDocument).OfType<PlanInfo>().ToList().AsReadOnly(), epoch),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    public ValueTask<PlanLookupOutcome> GetPlanBySlugAsync(string slug, CancellationToken cancellationToken) =>
        _cache.FindPlans(out _)?.FirstOrDefault(plan => plan.Slug == slug) is { } cached
            ? ValueTask.FromResult<PlanLookupOutcome>(cached)
            : FindPlanAsync("slug", slug, cancellationToken);

    public async ValueTask<SubscriptionOutcome> GetOrCreateSubscriptionAsync(string userId, CancellationToken cancellationToken) =>
        ToSubscriptionOutcome(await GetAccountBillingAsync(userId, provision: true, cancellationToken));

    public async ValueTask<SubscriptionOutcome> GetSubscriptionAsync(string userId, CancellationToken cancellationToken) =>
        ToSubscriptionOutcome(await GetAccountBillingAsync(userId, provision: false, cancellationToken));

    private static SubscriptionOutcome ToSubscriptionOutcome(AccountBillingOutcome billing) =>
        billing switch
        {
            AccountBilling account => account.Subscription,
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };

    private async ValueTask<PlanLookupOutcome> FindPlanAsync(string field, string value, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(Db, PlansCol, new QueryRequest(Where: Eq(field, value), Limit: 1, IncludeTotal: false), cancellationToken);
        return res switch
        {
            QueryResponse { Items: [var doc] } when PlanFromDocument(doc) is { } plan => plan,
            QueryResponse => new BillingNotFound($"Plan with {field} '{value}' not found."),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<SubscriptionDocOutcome> FindSubscriptionDocAsync(string field, string value, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            SubscriptionsCol,
            new QueryRequest(Where: Eq(field, value), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => r.Items[0],
            QueryResponse => new BillingNotFound($"Subscription with {field} '{value}' not found."),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<SubscriptionDocOutcome> EnsureSubscriptionDocAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return found switch
        {
            StoredDocument doc => doc,
            BillingNotFound => await ProvisionFreeSubscriptionAsync(userId, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<SubscriptionDocOutcome> ProvisionFreeSubscriptionAsync(string userId, CancellationToken cancellationToken)
    {
        var free = await GetPlanBySlugAsync(FreePlanSlug, cancellationToken);
        return free switch
        {
            PlanInfo plan => await InsertSubscriptionAsync(userId, plan, cancellationToken),
            BillingNotFound => new BillingStorageError("Default free plan is missing."),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<SubscriptionDocOutcome> InsertSubscriptionAsync(string userId, PlanInfo plan, CancellationToken cancellationToken)
    {
        var payload = BuildObject(writer =>
        {
            writer.WriteString("user_id", userId);
            writer.WriteString("plan_id", plan.Id);
            writer.WriteString("status", ActiveStatus);
            writer.WriteBoolean("cancel_at_period_end", false);
        });
        var inserted = await engine.InsertDocumentAsync(Db, SubscriptionsCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => doc,
            UniqueConstraintFailure => await FindSubscriptionDocAsync("user_id", userId, cancellationToken),
            ForeignKeyFailure => new BillingNotFound($"User '{userId}' not found."),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<SubscriptionOutcome> WriteCustomerIdAsync(
        string userId,
        string accountId,
        string stripeCustomerId,
        CancellationToken cancellationToken)
    {
        var payload = BuildObject(writer => writer.WriteString("stripe_customer_id", stripeCustomerId));
        var updated = await engine.UpdateDocumentAsync(Db, SubscriptionsCol, accountId, payload, partial: true, cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument => await GetSubscriptionAsync(userId, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            UniqueConstraintFailure u => Failed(u),
            ForeignKeyFailure fk => Failed(fk),
            StorageFailure s => Failed(s),
        };
    }

    private static PlanInfo? PlanFromDocument(StoredDocument doc) =>
        ToPlanInfo(doc.Id, doc.Data);

    private static PlanInfo? ToPlanInfo(string id, IReadOnlyDictionary<string, JsonElement> data) =>
        OptionalString(data, "slug") is { } slug
        && OptionalString(data, "name") is { } name
        && OptionalLong(data, "monthly_price_cents") is { } price
        && OptionalString(data, "currency") is { } currency
        && OptionalLong(data, "max_projects") is { } projects
        && OptionalLong(data, "max_databases_per_project") is { } databases
        && OptionalLong(data, "max_buckets_per_project") is { } buckets
        && OptionalLong(data, "max_storage_bytes") is { } storage
        && OptionalLong(data, "max_monthly_requests") is { } requests
            ? new PlanInfo(
                id,
                slug,
                name,
                price,
                currency,
                OptionalString(data, "stripe_price_id"),
                new PlanLimits(
                    ToInt(projects),
                    ToInt(databases),
                    ToInt(buckets),
                    storage,
                    requests,
                    OptionalLong(data, MaxMembersField) is { } members ? ToInt(members) : DefaultMaxMembers(slug)))
            : null;

    private static string RequiredString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String && element.GetString() is { } value
            ? value
            : throw new UnreachableException($"Missing string field '{field}'.");

    private static string? OptionalString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static long RequiredLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : throw new UnreachableException($"Missing integer field '{field}'.");

    private static DateTimeOffset? OptionalDate(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        OptionalString(data, field) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;

    private static int ToInt(long value) =>
        (int)Math.Clamp(value, int.MinValue, int.MaxValue);

    private static string? NullIfEmpty(string value) =>
        value.Length > 0 ? value : null;

    private async ValueTask<DocumentsOutcome> ListAllDocsAsync(
        string collection,
        FilterNode filter,
        IReadOnlyList<string> select,
        CancellationToken cancellationToken,
        bool missingIsEmpty = false)
    {
        List<StoredDocument>? collected = null;
        var where = filter;
        while (true)
        {
            var page = await QueryPageAsync(collection, where, [new SortSpec("id")], select, cancellationToken, missingIsEmpty);
            var items = page switch
            {
                IReadOnlyList<StoredDocument> rows => rows,
                BillingStorageError => null,
            };
            if (items is null || (collected is null && items.Count < ScanPageSize))
            {
                return page;
            }

            (collected ??= []).AddRange(items);
            if (items.Count < ScanPageSize)
            {
                return collected;
            }

            where = new FilterNode(FilterOperator.And, Children: [filter, Gt("id", items[^1].Id)]);
        }
    }

    private async ValueTask<DocumentsOutcome> QueryPageAsync(
        string collection,
        FilterNode where,
        IReadOnlyList<SortSpec> sort,
        IReadOnlyList<string> select,
        CancellationToken cancellationToken,
        bool missingIsEmpty = false)
    {
        var res = await engine.QueryAsync(
            Db,
            collection,
            new QueryRequest(Where: where, Sort: sort, Select: select, Limit: ScanPageSize, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => r.Items,
            CollectionNotFound when missingIsEmpty => (IReadOnlyList<StoredDocument>)[],
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static FilterNode Gt(string field, string value) =>
        new(FilterOperator.Gt, field, BuildElement(writer => writer.WriteStringValue(value)));

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, BuildElement(writer => writer.WriteStringValue(value)));

    private static FilterNode Neq(string field, string value) =>
        new(FilterOperator.Neq, field, BuildElement(writer => writer.WriteStringValue(value)));

    private static JsonElement BuildObject(Action<Utf8JsonWriter> writeFields) =>
        BuildElement(writer =>
        {
            writer.WriteStartObject();
            writeFields(writer);
            writer.WriteEndObject();
        });

    private static JsonElement BuildElement(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        write(writer);
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static BillingStorageError Failed(CollectionNotFound notFound) =>
        new($"Collection '{notFound.Name}' not found.");

    private static BillingStorageError Failed(DocumentNotFound notFound) =>
        new($"Document '{notFound.Id}' not found in '{notFound.Collection}'.");

    private static BillingStorageError Failed(EngineValidationFailure validation) =>
        new(validation.Message);

    private static BillingStorageError Failed(UniqueConstraintFailure unique) =>
        new(unique.Detail);

    private static BillingStorageError Failed(ForeignKeyFailure foreignKey) =>
        new(foreignKey.Detail);

    private static BillingStorageError Failed(StorageFailure storage) =>
        new(storage.Detail);
}
