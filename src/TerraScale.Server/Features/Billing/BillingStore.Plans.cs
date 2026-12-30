using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Billing;

public readonly record struct PlansChecked(int Kept, int FormerIds, IReadOnlyList<string> Unknown);

public readonly union CheckPlansOutcome(PlansChecked, BillingStorageError);

public sealed partial class BillingStore
{
    private const int DeferredScan = 1000;
    private const int FormerPlanScan = 100;

    private FrozenDictionary<string, string> _formerPlanIds = FrozenDictionary<string, string>.Empty;

    internal async ValueTask SeedMissingPlansAsync(CancellationToken cancellationToken)
    {
        foreach (var seed in DefaultPlans())
        {
            await SeedPlanAsync(seed, insertMissing: true, cancellationToken);
        }
    }

    internal async ValueTask<CheckPlansOutcome> CheckPlansAsync(bool readEvents, CancellationToken cancellationToken)
    {
        var listed = await engine.ListDeferredOpsAsync(Db, DeferredScan, cancellationToken);
        if (listed is not IReadOnlyList<DeferredOpInfo> waiting)
        {
            return new BillingStorageError(listed is StorageFailure failure ? failure.Detail : "The waiting entries could not be read.");
        }

        var rivals = waiting
            .Where(static op => op.Collection == PlansCol && op.DocId is not null)
            .Select(static op => (Id: op.DocId ?? string.Empty, Slug: SlugOf(op)))
            .Where(static rival => rival.Slug is not null)
            .Select(static rival => (rival.Id, Slug: rival.Slug ?? string.Empty))
            .ToArray();
        if (await LoadCachedPlansAsync(cancellationToken) is CachedPlans present)
        {
            LearnFormerPlans(present.Plans.Select(static plan => (plan.Id, plan.Slug)));
        }

        var formerBefore = _formerPlanIds.Count;
        LearnFormerPlans(rivals);
        var unknown = readEvents ? await ReadFormerPlansAsync(cancellationToken) : new FormerPlansRead([]);
        if (unknown is BillingStorageError unread)
        {
            return unread;
        }

        var kept = 0;
        foreach (var (id, slug) in rivals)
        {
            if (await FindPlanAsync("slug", slug, cancellationToken) is not PlanInfo plan
                || StringComparer.Ordinal.Compare(plan.Id, id) >= 0
                || DefaultPlans().FirstOrDefault(seed => seed.Slug == slug) is not { } seed)
            {
                continue;
            }

            var seeded = EffectiveSeed(plan, seed);
            var problem = await KeepPlanAsync(plan, seeded, cancellationToken) ?? await KeepPlanAsync(plan, seeded, cancellationToken);
            if (problem is not null)
            {
                return new BillingStorageError(problem);
            }

            kept++;
        }

        return new PlansChecked(kept, _formerPlanIds.Count - formerBefore, unknown is FormerPlansRead read ? read.Unknown : []);
    }

    private readonly record struct FormerPlansRead(IReadOnlyList<string> Unknown);

    private readonly union FormerPlansOutcome(FormerPlansRead, BillingStorageError);

    private void LearnFormerPlans(IEnumerable<(string Id, string Slug)> found)
    {
        var known = new Dictionary<string, string>(_formerPlanIds, StringComparer.Ordinal);
        foreach (var (id, slug) in found)
        {
            known.TryAdd(id, slug);
        }

        if (known.Count > _formerPlanIds.Count)
        {
            Volatile.Write(ref _formerPlanIds, known.ToFrozenDictionary(StringComparer.Ordinal));
            _cache.ClearAll();
        }
    }

    private async ValueTask<FormerPlansOutcome> ReadFormerPlansAsync(CancellationToken cancellationToken)
    {
        var loaded = await LoadCachedPlansAsync(cancellationToken);
        if (loaded is not CachedPlans plans)
        {
            return loaded is BillingStorageError unread ? unread : new BillingStorageError("The plans could not be read.");
        }

        var unknown = new List<string>();
        var learned = new List<(string Id, string Slug)>();
        while (true)
        {
            FilterNode[] seen =
            [
                .. plans.ById.Keys.Concat(unknown).Concat(learned.Select(static plan => plan.Id))
                    .Select(static id => new FilterNode(FilterOperator.Neq, RowPlanField, BuildElement(writer => writer.WriteStringValue(id)))),
            ];
            var next = await QueryPageAsync(
                BillingEventsCol,
                new FilterNode(FilterOperator.And, Children: [NotNull(RowPlanField), .. seen]),
                SortByIdAsc,
                [RowPlanField],
                cancellationToken);
            if (next is not IReadOnlyList<StoredDocument> rows)
            {
                return next is BillingStorageError error ? error : new BillingStorageError("The payment events could not be read.");
            }

            if (rows.Count == 0 || OptionalString(rows[0].Data, RowPlanField) is not { } id)
            {
                LearnFormerPlans(learned);
                return new FormerPlansRead(unknown);
            }

            var slug = await SlugFromEventsAsync(id, plans, cancellationToken);
            switch (slug)
            {
                case BillingStorageError error:
                    return error;
                case BillingNotFound:
                    unknown.Add(id);
                    break;
                case PlanInfo plan:
                    learned.Add((id, plan.Slug));
                    break;
            }
        }
    }

    private async ValueTask<PlanLookupOutcome> SlugFromEventsAsync(string planId, CachedPlans plans, CancellationToken cancellationToken)
    {
        var page = await engine.QueryAsync(
            Db,
            BillingEventsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: [Eq(RowPlanField, planId), NotCompacted()]),
                Limit: FormerPlanScan,
                IncludeTotal: false),
            cancellationToken);
        return page switch
        {
            QueryResponse found => found.Items
                .Select(row => RowFromPayload(row, plans)?.PlanId is { } id && plans.ById.TryGetValue(id, out var plan) ? plan : null)
                .FirstOrDefault(static plan => plan is not null) is { } match
                    ? match
                    : new BillingNotFound(planId),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static FilterNode NotCompacted() =>
        new(FilterOperator.Or, Children: [new FilterNode(FilterOperator.IsNull, CompactedField), new FilterNode(FilterOperator.Eq, CompactedField, JsonFalse)]);

    private async ValueTask<string?> KeepPlanAsync(PlanInfo plan, PlanSeed seed, CancellationToken cancellationToken) =>
        await UpdatePlanAsync(plan, seed, cancellationToken)
        ?? (plan.Slug == FreePlanSlug ? null : await RewriteSubscriptionsAsync(plan.Id, cancellationToken));

    private static string? SlugOf(DeferredOpInfo op)
    {
        using var payload = JsonDocument.Parse(op.Payload);
        return payload.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("slug", out var slug)
            && slug.ValueKind == JsonValueKind.String
                ? slug.GetString()
                : null;
    }

    private async ValueTask<string?> RewriteSubscriptionsAsync(string planId, CancellationToken cancellationToken)
    {
        var listed = await ListAllDocsAsync(SubscriptionsCol, Eq("plan_id", planId), ["plan_id"], cancellationToken);
        if (listed is not IReadOnlyList<StoredDocument> rows)
        {
            return listed is BillingStorageError error ? error.Message : "The subscriptions could not be read.";
        }

        var payload = BuildObject(writer => writer.WriteString("plan_id", planId));
        foreach (var row in rows)
        {
            var written = await engine.UpdateDocumentConditionalAsync(
                Db, SubscriptionsCol, row.Id, payload, partial: true, row.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), cancellationToken);
            var problem = written switch
            {
                StoredDocument => null,
                DocumentNotFound => null,
                PreconditionFailed => null,
                CollectionNotFound nf => Failed(nf).Message,
                EngineValidationFailure v => v.Message,
                UniqueConstraintFailure u => u.Detail,
                ForeignKeyFailure fk => fk.Detail,
                StorageFailure f => f.Detail,
            };
            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    private static string PlanIdOf(string slug)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"plan:{slug}"));
        hash.AsSpan(0, 6).Fill(byte.MaxValue);
        return new Ulid(hash.AsSpan(0, 16)).ToString();
    }
}
