using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore : IServerInitializer
{
    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        return new StartupReady();
    }
    private const string LastEventCreatedField = "last_stripe_event_created";
    private const string LastEventIdField = "last_stripe_event_id";
    private const string LastEventTypeField = "last_stripe_event_type";
    private const string CompactedField = "compacted";

    private sealed record PlanSeed(string Slug, string Name, long MonthlyPriceCents, string? StripePriceId, PlanLimits Limits);

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        await EnsureCollectionAsync(new CreateCollectionRequest(
            PlansCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("slug", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("name", FieldType.Text, Required: true),
                new FieldDefinition("monthly_price_cents", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("currency", FieldType.Text, Required: true),
                new FieldDefinition("stripe_price_id", FieldType.Text),
                new FieldDefinition("max_projects", FieldType.Whole, Required: true, Min: 1),
                new FieldDefinition("max_databases_per_project", FieldType.Whole, Required: true, Min: 1),
                new FieldDefinition("max_buckets_per_project", FieldType.Whole, Required: true, Min: 1),
                new FieldDefinition("max_storage_bytes", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("max_monthly_requests", FieldType.Whole, Required: true, Min: 0),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            SubscriptionsCol,
            CollectionMode.Schema,
            [
                PlatformStorage.IsSplit
                    ? new FieldDefinition("user_id", FieldType.Text, Required: true, Unique: true)
                    : new FieldDefinition("user_id", FieldType.Ref, Required: true, Unique: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("plan_id", FieldType.Ref, Required: true, RefCollection: PlansCol, OnDelete: OnDeleteAction.Restrict),
                new FieldDefinition(
                    "status",
                    FieldType.Text,
                    Required: true,
                    AllowedValues: [ActiveStatus, TrialingStatus, PastDueStatus, CanceledStatus, IncompleteStatus]),
                new FieldDefinition("stripe_customer_id", FieldType.Text),
                new FieldDefinition("stripe_subscription_id", FieldType.Text),
                new FieldDefinition("current_period_end", FieldType.DateTime),
                new FieldDefinition("cancel_at_period_end", FieldType.Bool, Required: true),
                new FieldDefinition(LastEventCreatedField, FieldType.Whole),
                new FieldDefinition(LastEventIdField, FieldType.Text),
                new FieldDefinition(LastEventTypeField, FieldType.Text),
            ]), cancellationToken);
        await EnsureFieldAsync(SubscriptionsCol, new FieldDefinition(LastEventCreatedField, FieldType.Whole), cancellationToken);
        await EnsureFieldAsync(SubscriptionsCol, new FieldDefinition(LastEventIdField, FieldType.Text), cancellationToken);
        await EnsureFieldAsync(SubscriptionsCol, new FieldDefinition(LastEventTypeField, FieldType.Text), cancellationToken);
        await EnsureIndexAsync(SubscriptionsCol, new CreateIndexRequest("subscriptions_stripe_customer", ["stripe_customer_id", "user_id"]), cancellationToken);
        await EnsureIndexAsync(SubscriptionsCol, new CreateIndexRequest("subscriptions_stripe_subscription", ["stripe_subscription_id"]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            ProjectPlanOverridesCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, Unique: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("plan_slug", FieldType.Text, Required: true, AllowedValues: AllowedOverridePlanSlugs),
                new FieldDefinition("granted_by", FieldType.Text, Required: true),
                new FieldDefinition("note", FieldType.Text),
                new FieldDefinition("updated_at", FieldType.DateTime, Required: true),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            BillingEventsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("stripe_event_id", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("event_type", FieldType.Text, Required: true),
                new FieldDefinition("payload", FieldType.Json, Required: true),
                new FieldDefinition("processed_at", FieldType.DateTime, Required: true),
                new FieldDefinition(CompactedField, FieldType.Bool),
            ]), cancellationToken);
        await EnsureCollectionAsync(new CreateCollectionRequest(
            InvoiceReviewsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("stripe_invoice_id", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("stripe_event_id", FieldType.Text, Required: true),
                new FieldDefinition("live_mode", FieldType.Bool, Required: true),
                new FieldDefinition("total_minor", FieldType.Whole, Required: true),
                new FieldDefinition("paid_minor", FieldType.Whole, Required: true),
                new FieldDefinition("currency", FieldType.Text),
                new FieldDefinition("event_at", FieldType.DateTime),
                new FieldDefinition("review_status", FieldType.Text, Required: true),
                new FieldDefinition("nfse_access_key", FieldType.Text),
            ]), cancellationToken);
        await EnsureFieldAsync(BillingEventsCol, new FieldDefinition(CompactedField, FieldType.Bool), cancellationToken);
        await EnsureCollectionAsync(new CreateCollectionRequest(
            RequestBudgets,
            CollectionMode.Schema,
            [
                PlatformStorage.IsSplit
                    ? new FieldDefinition("user_id", FieldType.Text, Required: true)
                    : new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("period", FieldType.Text, Required: true),
                new FieldDefinition("plan_slug", FieldType.Text, Required: true),
                new FieldDefinition("subscription_id", FieldType.Text, Required: true),
                new FieldDefinition("cap_cents", FieldType.Whole, Required: true, Min: 1),
                new FieldDefinition("rate_cents", FieldType.Whole, Required: true, Min: 1),
                new FieldDefinition("start_requests", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("stopped_at_requests", FieldType.Whole, Min: 0),
            ]), cancellationToken);
        await EnsureCollectionAsync(new CreateCollectionRequest(
            StripeUsage,
            CollectionMode.Schema,
            [
                new FieldDefinition("subscription_id", FieldType.Text, Required: true),
                new FieldDefinition("period", FieldType.Text, Required: true),
                new FieldDefinition("kind", FieldType.Text, Required: true),
                new FieldDefinition("quantity", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("user_id", FieldType.Text),
                new FieldDefinition("customer_id", FieldType.Text),
                new FieldDefinition("plan_slug", FieldType.Text),
                new FieldDefinition("requests", FieldType.Whole, Min: 0),
                new FieldDefinition("byte_hours", FieldType.Whole, Min: 0),
                new FieldDefinition("invoice_item", FieldType.Text),
            ],
            [
                new IndexDefinition("stripe_usage_month", ["subscription_id", "period", "kind"]),
                new IndexDefinition("stripe_usage_status", ["kind"]),
            ]), cancellationToken);
        await EnsureFieldAsync(RequestBudgets, new FieldDefinition("stripe_customer", FieldType.Text), cancellationToken);
        await EnsureFieldAsync(RequestBudgets, new FieldDefinition("epoch_at", FieldType.Whole, Min: 0), cancellationToken);
        await EnsureFieldAsync(RequestBudgets, new FieldDefinition("epoch_count", FieldType.Whole, Min: 0), cancellationToken);
        await EnsureFieldAsync(StripeUsage, new FieldDefinition("node_id", FieldType.Text), cancellationToken);
        await EnsureFieldAsync(StripeUsage, new FieldDefinition(AppliedBatchField, FieldType.Text), cancellationToken);
        await EnsureFieldAsync(StripeUsage, new FieldDefinition("rate_cents", FieldType.Whole, Min: 1), cancellationToken);
        await EnsureFieldAsync(StripeUsage, new FieldDefinition("rated_quantity", FieldType.Whole, Min: 0), cancellationToken);
        await EnsureCollectionAsync(new CreateCollectionRequest(
            StorageBudgets,
            CollectionMode.Schema,
            [
                PlatformStorage.IsSplit
                    ? new FieldDefinition("user_id", FieldType.Text, Required: true)
                    : new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("plan_slug", FieldType.Text, Required: true),
                new FieldDefinition("subscription_id", FieldType.Text, Required: true),
                new FieldDefinition("stripe_customer", FieldType.Text),
                new FieldDefinition("rate_cents", FieldType.Whole, Required: true, Min: 1),
                new FieldDefinition("extra_gib", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("previous_extra_gib", FieldType.Whole, Min: 0),
                new FieldDefinition("updated_at", FieldType.Whole, Min: 0),
            ]), cancellationToken);
        await EnsureFieldAsync(StorageBudgets, new FieldDefinition("epoch_at", FieldType.Whole, Min: 0), cancellationToken);
        await EnsureFieldAsync(StorageBudgets, new FieldDefinition("epoch_count", FieldType.Whole, Min: 0), cancellationToken);
        await EnsureCollectionAsync(new CreateCollectionRequest(
            RequestAlerts,
            CollectionMode.Schema,
            [
                PlatformStorage.IsSplit
                    ? new FieldDefinition("user_id", FieldType.Text, Required: true)
                    : new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("period", FieldType.Text, Required: true),
                new FieldDefinition("plan_slug", FieldType.Text, Required: true),
                new FieldDefinition("threshold", FieldType.Whole, Required: true),
            ]), cancellationToken);
        await EnsureFieldAsync(RequestAlerts, new FieldDefinition("resource", FieldType.Text), cancellationToken);
        await EnsureFieldAsync(RequestAlerts, new FieldDefinition("sent", FieldType.Whole, Min: 0), cancellationToken);
        await EnsureFieldAsync(RequestAlerts, new FieldDefinition("mailed", FieldType.Text), cancellationToken);
        FieldDefinition[] rowFields =
        [
            new(EventCreatedField, FieldType.Whole),
            new(RowSubscriptionField, FieldType.Text),
            new(RowCustomerField, FieldType.Text),
            new(RowUserField, FieldType.Text),
            new(RowStatusField, FieldType.Text),
            new(RowPeriodEndField, FieldType.DateTime),
            new(RowPlanField, FieldType.Text),
            new(RowCancelField, FieldType.Bool),
            new(RowSubscriptionCreatedField, FieldType.Whole),
            new(RowCheckoutPaidField, FieldType.Bool),
        ];
        foreach (var field in rowFields)
        {
            await EnsureFieldAsync(BillingEventsCol, field, cancellationToken);
        }

        await EnsureIndexAsync(BillingEventsCol, new CreateIndexRequest("billing_events_user", [RowUserField, "id"]), cancellationToken);
        await EnsureIndexAsync(BillingEventsCol, new CreateIndexRequest("billing_events_customer", [RowCustomerField, "id"]), cancellationToken);
        await EnsureIndexAsync(BillingEventsCol, new CreateIndexRequest("billing_events_subscription", [RowSubscriptionField, "id"]), cancellationToken);
        await EnsureIndexAsync(BillingEventsCol, new CreateIndexRequest("billing_events_unextracted", [EventCreatedField, "id"]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            UsageRequestsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("period", FieldType.Text, Required: true),
                new FieldDefinition("node_id", FieldType.Text, Required: true),
                new FieldDefinition("requests_count", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition(AppliedBatchField, FieldType.Text),
            ],
            [
                new IndexDefinition("usage_requests_project_period", ["project_id", "period"]),
            ]), cancellationToken);
        await EnsureFieldAsync(UsageRequestsCol, new FieldDefinition(AppliedBatchField, FieldType.Text), cancellationToken);

        foreach (var field in new[] { "rows_read", "rows_written", "frames", "bytes_in", "bytes_out" })
        {
            await EnsureFieldAsync(UsageRequestsCol, new FieldDefinition(field, FieldType.Whole, Min: 0), cancellationToken);
        }

        await BackfillAccountMetersAsync(cancellationToken);
        await EnsureFieldAsync(ProjectsCol, new FieldDefinition("personal_owner", FieldType.Text), cancellationToken);
        await EnsureIndexAsync(ProjectsCol, new CreateIndexRequest("personal_project", ["personal_owner"], Unique: true), cancellationToken);

        var seeds = DefaultPlans();
        for (var i = 0; i < seeds.Length; i++)
        {
            await SeedPlanAsync(seeds[i], insertMissing: !discovery.IsConfigured, cancellationToken);
        }
    }

    private async ValueTask BackfillAccountMetersAsync(CancellationToken ct)
    {
        const string marker = "account_requests_v1";
        var existing = await ReadMeterAsync(marker, ct);
        if (existing is StoredDocument)
        {
            return;
        }
        if (existing is BillingStorageError error)
        {
            throw new InvalidOperationException(error.Message);
        }

        var cursor = string.Empty;
        while (true)
        {
            var page = await QueryPageAsync(UsageRequestsCol, Gt("id", cursor), [new SortSpec("id")],
                ["project_id", "period", "node_id", "requests_count", AppliedBatchField], ct);
            if (page is BillingStorageError failure)
            {
                throw new InvalidOperationException(failure.Message);
            }
            if (page is not IReadOnlyList<StoredDocument> rows || rows.Count == 0)
            {
                break;
            }

            foreach (var row in rows)
            {
                if (OptionalString(row.Data, "project_id") is not { } project || PlatformIdentity.IsPlatformProject(project)
                    || OptionalString(row.Data, "period") is not { } period || OptionalString(row.Data, "node_id") is not { } node)
                {
                    continue;
                }

                var owner = await ResolveProjectOwnerAsync(project, ct);
                if (owner is BillingStorageError lookup)
                {
                    throw new InvalidOperationException(lookup.Message);
                }
                if (owner is ProjectOwner found)
                {
                    var meter = AccountMeter(found.OwnerId, period, node, row.Id,
                        RequiredLong(row.Data, "requests_count"), OptionalString(row.Data, AppliedBatchField));
                    if (await AddMeterAsync(meter.Id!, meter.Data!.Value, ct) is { } failed)
                    {
                        throw new InvalidOperationException(failed.Message);
                    }
                }
            }
            cursor = rows[^1].Id;
        }

        if (await AddMeterAsync(marker, BuildObject(writer => MeterFields(writer, marker, CurrentPeriod(), "migration", 0)), ct) is { } save)
        {
            throw new InvalidOperationException(save.Message);
        }
    }

    internal const long HobbyPriceCents = 300;

    private PlanSeed[] DefaultPlans() =>
    [
        new PlanSeed(FreePlanSlug, "Free", 0, null, new PlanLimits(1, 5, 5, 5_368_709_120L, 3_000_000L)),
        new PlanSeed("hobby", "Hobby", HobbyPriceCents, NullIfEmpty(config.Stripe.HobbyPriceId), new PlanLimits(4, 10, 10, 10_737_418_240L, 10_000_000L)),
        new PlanSeed("enterprise", "Enterprise", 99_900, NullIfEmpty(config.Stripe.EnterprisePriceId), new PlanLimits(100, -1, 100, 536_870_912_000L, 0L)),
        new PlanSeed("pro", "Pro", 2900, NullIfEmpty(config.Stripe.ProPriceId), new PlanLimits(20, -1, 20, 53_687_091_200L, 100_000_000L)),
        new PlanSeed("scale", "Scale", 9900, NullIfEmpty(config.Stripe.ScalePriceId), new PlanLimits(100, 100, 100, 536_870_912_000L, 50_000_000L)),
    ];

    private async ValueTask EnsureCollectionAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(Db, request, cancellationToken);
        var failure = outcome switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => v.Message,
            StorageFailure s => s.Detail,
        };
        if (failure is { } message)
        {
            throw new InvalidOperationException($"Billing collection '{request.Name}' setup failed: {message}");
        }
    }

    private async ValueTask EnsureFieldAsync(string collection, FieldDefinition field, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(Db, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(candidate => candidate.Name == field.Name),
            CollectionNotFound nf => throw new InvalidOperationException($"Billing collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"Billing storage failed: {s.Detail}"),
        };
        if (present)
        {
            return;
        }

        var added = await engine.AddFieldAsync(Db, collection, field, cancellationToken);
        var failure = added switch
        {
            CollectionDefinition => null,
            CollectionNotFound nf => $"collection '{nf.Name}' is missing",
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is { } message)
        {
            throw new InvalidOperationException($"Billing field '{collection}.{field.Name}' setup failed: {message}");
        }
    }

    private async ValueTask EnsureIndexAsync(string collection, CreateIndexRequest index, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(Db, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Indexes.Any(candidate => candidate.Name == index.Name),
            CollectionNotFound nf => throw new InvalidOperationException($"Billing collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"Billing storage failed: {s.Detail}"),
        };
        if (present)
        {
            return;
        }

        var created = await engine.CreateIndexAsync(Db, collection, index, cancellationToken);
        var failure = created switch
        {
            CollectionDefinition => null,
            CollectionNotFound nf => $"collection '{nf.Name}' is missing",
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is { } message)
        {
            throw new InvalidOperationException($"Billing index '{collection}.{index.Name}' setup failed: {message}");
        }
    }

    private async ValueTask SeedPlanAsync(PlanSeed seed, bool insertMissing, CancellationToken cancellationToken)
    {
        var existing = await GetPlanBySlugAsync(seed.Slug, cancellationToken);
        var failure = existing switch
        {
            PlanInfo plan => await SyncPlanAsync(plan, seed, cancellationToken),
            BillingNotFound => insertMissing ? await InsertPlanAsync(seed, cancellationToken) : null,
            BillingStorageError s => s.Message,
        };
        if (failure is { } message)
        {
            throw new InvalidOperationException($"Billing plan '{seed.Slug}' seed failed: {message}");
        }
    }

    private static void WritePlanFields(System.Text.Json.Utf8JsonWriter writer, PlanSeed seed)
    {
        writer.WriteString("name", seed.Name);
        writer.WriteNumber("monthly_price_cents", seed.MonthlyPriceCents);
        writer.WriteString("currency", "usd");
        writer.WriteString("stripe_price_id", seed.StripePriceId);
        writer.WriteNumber("max_projects", seed.Limits.MaxProjects);
        writer.WriteNumber("max_databases_per_project", seed.Limits.MaxDatabasesPerProject < 0 ? int.MaxValue : seed.Limits.MaxDatabasesPerProject);
        writer.WriteNumber("max_buckets_per_project", seed.Limits.MaxBucketsPerProject);
        writer.WriteNumber("max_storage_bytes", seed.Limits.MaxStorageBytes);
        writer.WriteNumber("max_monthly_requests", seed.Limits.MaxMonthlyRequests);
    }

    private async ValueTask<string?> InsertPlanAsync(PlanSeed seed, CancellationToken cancellationToken)
    {
        var payload = BuildObject(writer =>
        {
            writer.WriteString("slug", seed.Slug);
            WritePlanFields(writer, seed);
        });
        var inserted = await engine.InsertDocumentAsync(Db, PlansCol, payload, PlanIdOf(seed.Slug), cancellationToken);
        return inserted switch
        {
            StoredDocument => null,
            UniqueConstraintFailure => null,
            CollectionNotFound nf => Failed(nf).Message,
            DocumentNotFound dnf => Failed(dnf).Message,
            EngineValidationFailure v => v.Message,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
    }

    private async ValueTask<string?> SyncPlanAsync(PlanInfo plan, PlanSeed seed, CancellationToken cancellationToken)
    {
        var effectiveSeed = EffectiveSeed(plan, seed);
        if (plan.Name == effectiveSeed.Name
            && plan.MonthlyPriceCents == effectiveSeed.MonthlyPriceCents
            && plan.Currency == "usd"
            && plan.StripePriceId == effectiveSeed.StripePriceId
            && plan.Limits == effectiveSeed.Limits.ForPlan(effectiveSeed.Slug))
        {
            return null;
        }

        return await UpdatePlanAsync(plan, effectiveSeed, cancellationToken);
    }

    private PlanSeed EffectiveSeed(PlanInfo plan, PlanSeed seed) =>
        seed.StripePriceId is null && plan.StripePriceId is { Length: > 0 } && !config.Stripe.IsConfigured
            ? seed with { StripePriceId = plan.StripePriceId }
            : seed;

    private async ValueTask<string?> UpdatePlanAsync(PlanInfo plan, PlanSeed seed, CancellationToken cancellationToken)
    {
        var payload = BuildObject(writer => WritePlanFields(writer, seed));
        var updated = await engine.UpdateDocumentAsync(Db, PlansCol, plan.Id, payload, partial: true, cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument => null,
            CollectionNotFound nf => Failed(nf).Message,
            DocumentNotFound dnf => Failed(dnf).Message,
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
    }
}
