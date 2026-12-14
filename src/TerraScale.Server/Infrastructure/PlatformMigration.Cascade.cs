using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private sealed record CascadeEdge(string Child, string Field, string Parent, OnDeleteAction OnDelete);

    private sealed record CascadeTarget(string Collection, string Id, int Depth);

    private sealed record NullTarget(string Collection, string Id, string Field);

    private sealed record CascadePlan(IReadOnlyList<CascadeTarget> Deletes, IReadOnlyList<NullTarget> Nulls);

    private readonly union CascadePlanRead(CascadePlan, StepFailure);

    private static CascadeEdge[] CascadeEdges(IReadOnlyList<CollectionDefinition> legacy) =>
        legacy
            .SelectMany(static collection => collection.Fields
                .Where(static field => field is { Type: FieldType.Ref, RefCollection: not null, OnDelete: OnDeleteAction.Cascade or OnDeleteAction.SetNull })
                .Select(field => new CascadeEdge(collection.Name, field.Name, field.RefCollection!, field.OnDelete)))
            .ToArray();

    private static bool CrossesStores(CascadeEdge[] edges, string collection) =>
        Reaches(edges, collection, new HashSet<string>(StringComparer.Ordinal));

    private static bool Reaches(CascadeEdge[] edges, string collection, HashSet<string> seen)
    {
        if (!seen.Add(collection))
        {
            return false;
        }

        foreach (var edge in edges.Where(edge => string.Equals(edge.Parent, collection, StringComparison.Ordinal)))
        {
            if (!string.Equals(PlatformMigrationLayout.SplitStoreFor(edge.Child), PlatformMigrationLayout.SplitStoreFor(edge.Parent), StringComparison.Ordinal)
                || Reaches(edges, edge.Child, seen))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<CascadePlanRead> PlanCascadeAsync(
        CascadeEdge[] edges,
        string collection,
        string id,
        CancellationToken cancellationToken)
    {
        var deletes = new List<CascadeTarget>();
        var nulls = new List<NullTarget>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { $"{collection}/{id}" };
        var queue = new Queue<CascadeTarget>();
        queue.Enqueue(new CascadeTarget(collection, id, 0));
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var edge in edges.Where(edge => string.Equals(edge.Parent, parent.Collection, StringComparison.Ordinal)))
            {
                var found = await ReferencingIdsAsync(edge, parent.Id, cancellationToken);
                var (children, failure) = Split(found);
                if (failure is not null)
                {
                    return new StepFailure(failure);
                }

                foreach (var child in children)
                {
                    if (edge.OnDelete == OnDeleteAction.SetNull)
                    {
                        nulls.Add(new NullTarget(edge.Child, child, edge.Field));
                        continue;
                    }

                    if (seen.Add($"{edge.Child}/{child}"))
                    {
                        var target = new CascadeTarget(edge.Child, child, parent.Depth + 1);
                        deletes.Add(target);
                        queue.Enqueue(target);
                    }
                }
            }
        }

        return new CascadePlan(deletes.OrderByDescending(static target => target.Depth).ToArray(), nulls);
    }

    private async ValueTask<IdsRead> ReferencingIdsAsync(CascadeEdge edge, string parentId, CancellationToken cancellationToken)
    {
        var databaseKey = PlatformMigrationLayout.SplitStoreFor(edge.Child);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var match = new FilterNode(FilterOperator.Eq, edge.Field, JsonSerializer.SerializeToElement(parentId, ServerJson.Options));
        string? afterId = null;
        while (true)
        {
            var where = afterId is null
                ? match
                : new FilterNode(FilterOperator.And, Children: [match, new FilterNode(FilterOperator.Gt, "id", JsonSerializer.SerializeToElement(afterId, ServerJson.Options))]);
            var queried = await Staging.QueryAsync(
                databaseKey,
                edge.Child,
                new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: _options.BatchSize, IncludeTotal: false),
                cancellationToken);
            IReadOnlyList<StoredDocument>? page = queried switch
            {
                QueryResponse response => response.Items,
                CollectionNotFound => Array.Empty<StoredDocument>(),
                EngineValidationFailure => null,
                StorageFailure => null,
            };
            if (page is null)
            {
                return new StepFailure($"{databaseKey}.{edge.Child}: references to {parentId} could not be read.");
            }

            foreach (var document in page)
            {
                ids.Add(document.Id);
            }

            if (page.Count < _options.BatchSize)
            {
                return ids;
            }

            afterId = page[^1].Id;
        }
    }

    private async ValueTask<string?> ApplyCascadeAsync(CascadePlan plan, CancellationToken cancellationToken)
    {
        foreach (var target in plan.Deletes)
        {
            var databaseKey = PlatformMigrationLayout.SplitStoreFor(target.Collection);
            var deleted = await Staging.DeleteDocumentAsync(databaseKey, target.Collection, target.Id, cancellationToken);
            var failure = deleted switch
            {
                DocumentDeleted => null,
                DocumentNotFound => null,
                CollectionNotFound => null,
                ForeignKeyFailure foreignKey => foreignKey.Detail,
                StorageFailure storage => storage.Detail,
            };
            if (failure is not null)
            {
                return $"{databaseKey}.{target.Collection}/{target.Id}: {failure}";
            }
        }

        foreach (var target in plan.Nulls)
        {
            var databaseKey = PlatformMigrationLayout.SplitStoreFor(target.Collection);
            var payload = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { [target.Field] = null }, ServerJson.Options);
            var updated = await Staging.UpdateDocumentAsync(databaseKey, target.Collection, target.Id, payload, cancellationToken: cancellationToken);
            var failure = updated switch
            {
                StoredDocument => null,
                DocumentNotFound => null,
                CollectionNotFound => null,
                EngineValidationFailure invalid => invalid.Message,
                UniqueConstraintFailure unique => unique.Detail,
                ForeignKeyFailure foreignKey => foreignKey.Detail,
                StorageFailure storage => storage.Detail,
            };
            if (failure is not null)
            {
                return $"{databaseKey}.{target.Collection}/{target.Id}: {failure}";
            }
        }

        return null;
    }

    private async ValueTask<ApplyRead> ApplyCapturedAsync(
        CascadeEdge[] edges,
        IReadOnlyList<OpLogEntry> entries,
        CancellationToken cancellationToken)
    {
        long applied = 0;
        var pending = new List<OpLogEntry>();
        foreach (var entry in entries)
        {
            var cascades = string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                && entry.DocId is { Length: > 0 }
                && CrossesStores(edges, entry.Collection);
            if (!cascades)
            {
                pending.Add(entry);
                continue;
            }

            var flushed = Split(await ApplyGroupedAsync(pending, cancellationToken));
            pending.Clear();
            if (flushed.Failure is not null)
            {
                return new StepFailure(flushed.Failure);
            }

            applied += flushed.Applied;
            var (plan, planFailure) = SplitPlan(await PlanCascadeAsync(edges, entry.Collection, entry.DocId!, cancellationToken));
            if (plan is null)
            {
                return new StepFailure(planFailure ?? entry.Collection);
            }

            var root = Split(await ApplyEntriesAsync(Staging, PlatformMigrationLayout.SplitStoreFor(entry.Collection), [entry], cancellationToken));
            if (root.Failure is not null)
            {
                return new StepFailure(root.Failure);
            }

            if (await ApplyCascadeAsync(plan, cancellationToken) is { } cascadeFailure)
            {
                return new StepFailure(cascadeFailure);
            }

            applied += root.Applied + plan.Deletes.Count + plan.Nulls.Count;
        }

        var rest = Split(await ApplyGroupedAsync(pending, cancellationToken));
        return rest.Failure is null ? new Applied((int)(applied + rest.Applied), 0) : new StepFailure(rest.Failure);
    }

    private async ValueTask<ApplyRead> ApplyGroupedAsync(IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        long applied = 0;
        foreach (var group in entries.GroupBy(static entry => PlatformMigrationLayout.SplitStoreFor(entry.Collection), StringComparer.Ordinal)
            .OrderBy(static group => string.Equals(group.Key, PlatformMigrationLayout.AuthDb, StringComparison.Ordinal) ? 0 : 1))
        {
            var (count, failure) = Split(await ApplyEntriesAsync(Staging, group.Key, group.ToArray(), cancellationToken));
            if (failure is not null)
            {
                return new StepFailure(failure);
            }

            applied += count;
        }

        return new Applied((int)applied, 0);
    }

    private static (CascadePlan? Plan, string? Failure) SplitPlan(CascadePlanRead read) =>
        read switch
        {
            CascadePlan plan => (plan, null),
            StepFailure failure => (null, failure.Detail),
        };
}
