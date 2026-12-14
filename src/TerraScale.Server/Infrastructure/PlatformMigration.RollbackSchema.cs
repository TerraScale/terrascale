using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private sealed record SplitCollection(string Store, CollectionDefinition Definition);

    private sealed record SchemaPlan(
        IReadOnlyList<SplitCollection> Create,
        IReadOnlyList<(string Collection, FieldDefinition Field)> Fields,
        IReadOnlyList<(string Collection, IndexDefinition Index)> Indexes,
        IReadOnlyList<(string Collection, RelationDefinition Relation)> Relations,
        IReadOnlyList<string> Drift);

    private readonly union SplitSchemaRead(IReadOnlyList<SplitCollection>, StepFailure);

    private async ValueTask<SplitSchemaRead> ReadSplitSchemaAsync(IReadOnlyList<string> stores, CancellationToken cancellationToken)
    {
        var collections = new List<SplitCollection>();
        foreach (var store in stores)
        {
            var (listed, failure) = Split(await ListCollectionsAsync(Live, store, cancellationToken));
            if (failure is not null)
            {
                return new StepFailure(failure);
            }

            collections.AddRange(listed.Select(definition => new SplitCollection(store, definition)));
        }

        return collections;
    }

    private static SchemaPlan PlanLegacySchema(IReadOnlyList<SplitCollection> split, IReadOnlyList<CollectionDefinition> legacy)
    {
        var legacyByName = legacy.ToDictionary(static definition => definition.Name, StringComparer.Ordinal);
        var drift = split
            .GroupBy(static collection => collection.Definition.Name, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => $"{group.Key} exists in {string.Join(" and ", group.Select(static collection => collection.Store))}")
            .ToList();
        var create = new List<SplitCollection>();
        var fields = new List<(string, FieldDefinition)>();
        var indexes = new List<(string, IndexDefinition)>();
        var relations = new List<(string, RelationDefinition)>();
        foreach (var collection in split)
        {
            var current = collection.Definition;
            if (!legacyByName.TryGetValue(current.Name, out var original))
            {
                create.Add(collection);
                continue;
            }

            var expected = PlatformMigrationLayout.ToSplitDefinition(original);
            if (expected.Mode != current.Mode)
            {
                drift.Add($"{current.Name} changed mode from {original.Mode} to {current.Mode}");
            }

            var expectedFields = (expected.Fields ?? []).ToDictionary(static field => field.Name, FieldSignature, StringComparer.Ordinal);
            var currentFields = current.Fields.ToDictionary(static field => field.Name, StringComparer.Ordinal);
            foreach (var (name, signature) in expectedFields)
            {
                drift.Add(currentFields.TryGetValue(name, out var found)
                    ? string.Equals(FieldSignature(found), signature, StringComparison.Ordinal) ? string.Empty : $"{current.Name}.{name} changed definition"
                    : $"{current.Name}.{name} was dropped");
            }

            fields.AddRange(current.Fields.Where(field => !expectedFields.ContainsKey(field.Name)).Select(field => (current.Name, field)));
            var expectedIndexes = (expected.Indexes ?? []).ToDictionary(static index => index.Name, IndexSignature, StringComparer.Ordinal);
            foreach (var index in current.Indexes)
            {
                if (!expectedIndexes.TryGetValue(index.Name, out var signature))
                {
                    indexes.Add((current.Name, index));
                }
                else if (!string.Equals(signature, IndexSignature(index), StringComparison.Ordinal))
                {
                    drift.Add($"{current.Name} index {index.Name} changed definition");
                }
            }

            drift.AddRange(expectedIndexes.Keys
                .Where(name => current.Indexes.All(index => !string.Equals(index.Name, name, StringComparison.Ordinal)))
                .Select(name => $"{current.Name} index {name} was dropped"));
            var expectedRelations = (expected.Relations ?? []).Select(RelationSignature).ToHashSet(StringComparer.Ordinal);
            relations.AddRange(current.Relations.Where(relation => !expectedRelations.Contains(RelationSignature(relation))).Select(relation => (current.Name, relation)));
            drift.AddRange(expectedRelations
                .Where(signature => current.Relations.All(relation => !string.Equals(RelationSignature(relation), signature, StringComparison.Ordinal)))
                .Select(signature => $"{current.Name} relation {signature} was dropped"));
        }

        return new SchemaPlan(create, fields, indexes, relations, drift.Where(static problem => problem.Length > 0).ToArray());
    }

    private async ValueTask<MigrationCheck> ReconcileLegacySchemaAsync(IReadOnlyList<string> stores, CancellationToken cancellationToken)
    {
        var read = await ReadSplitSchemaAsync(stores, cancellationToken);
        var (split, splitFailure) = read switch
        {
            IReadOnlyList<SplitCollection> collections => (collections, (string?)null),
            StepFailure failure => ((IReadOnlyList<SplitCollection>)[], failure.Detail),
        };
        var (legacy, legacyFailure) = Split(await ListCollectionsAsync(RollbackStage, PlatformMigrationLayout.SystemDb, cancellationToken));
        if ((splitFailure ?? legacyFailure) is { } readFailure)
        {
            return Fail("legacy_schema", readFailure);
        }

        var plan = PlanLegacySchema(split, legacy);
        if (plan.Drift.Count > 0)
        {
            return Fail("legacy_schema", $"the split schema drifted in ways the legacy layout cannot absorb: {string.Join("; ", plan.Drift)}");
        }

        var problems = new List<string>();
        var pending = plan.Create.ToList();
        var created = new List<string>();
        var known = legacy.Select(static definition => definition.Name).ToHashSet(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var ready = pending
                .Where(collection => collection.Definition.Fields.All(field => field.RefCollection is not { } target
                    || known.Contains(target)
                    || string.Equals(target, collection.Definition.Name, StringComparison.Ordinal)))
                .ToArray();
            if (ready.Length == 0)
            {
                problems.Add($"{string.Join(", ", pending.Select(static collection => collection.Definition.Name))} reference collections that do not exist");
                break;
            }

            foreach (var collection in ready)
            {
                var definition = collection.Definition;
                var request = new CreateCollectionRequest(definition.Name, definition.Mode, definition.Fields, definition.Indexes, definition.Relations);
                problems.Add(await RollbackStage.CreateCollectionAsync(PlatformMigrationLayout.SystemDb, request, cancellationToken) switch
                {
                    CollectionDefinition => string.Empty,
                    CollectionAlreadyExists => $"{definition.Name} already exists",
                    EngineValidationFailure invalid => $"{definition.Name}: {invalid.Message}",
                    StorageFailure failure => $"{definition.Name}: {failure.Detail}",
                });
                known.Add(definition.Name);
                created.Add($"{collection.Store}.{definition.Name}");
                pending.Remove(collection);
            }
        }

        foreach (var (collection, field) in plan.Fields)
        {
            problems.Add(Altered($"{collection}.{field.Name}", await RollbackStage.AddFieldAsync(PlatformMigrationLayout.SystemDb, collection, field, cancellationToken)));
        }

        foreach (var (collection, index) in plan.Indexes)
        {
            var request = new CreateIndexRequest(index.Name, index.Fields, index.Unique);
            problems.Add(Altered($"{collection} index {index.Name}", await RollbackStage.CreateIndexAsync(PlatformMigrationLayout.SystemDb, collection, request, cancellationToken)));
        }

        foreach (var (collection, relation) in plan.Relations)
        {
            problems.Add(Altered($"{collection} relation {relation.Name}", await RollbackStage.AddRelationAsync(PlatformMigrationLayout.SystemDb, collection, relation, cancellationToken)));
        }

        problems.RemoveAll(static problem => problem.Length == 0);
        if (problems.Count > 0)
        {
            return Fail("legacy_schema", string.Join("; ", problems));
        }

        var changes = new List<string>();
        if (created.Count > 0)
        {
            changes.Add($"created {string.Join(", ", created)} with their split definitions");
        }

        changes.AddRange(plan.Fields.Select(static item => $"added field {item.Collection}.{item.Field.Name}"));
        changes.AddRange(plan.Indexes.Select(static item => $"added index {item.Collection}.{item.Index.Name}"));
        changes.AddRange(plan.Relations.Select(static item => $"added relation {item.Collection}.{item.Relation.Name}"));
        return Pass("legacy_schema", changes.Count == 0
            ? "the split schema has no post-cutover changes"
            : $"carried post-cutover schema changes into the legacy layout: {string.Join("; ", changes)}");
    }

    private static string Altered(string target, AlterCollectionOutcome outcome) =>
        outcome switch
        {
            CollectionDefinition => string.Empty,
            CollectionNotFound missing => $"{target}: {missing.Name} is missing",
            EngineValidationFailure invalid => $"{target}: {invalid.Message}",
            UniqueConstraintFailure unique => $"{target}: {unique.Detail}",
            ForeignKeyFailure foreignKey => $"{target}: {foreignKey.Detail}",
            StorageFailure failure => $"{target}: {failure.Detail}",
        };

    private static string FieldSignature(FieldDefinition field) =>
        string.Join(
            ",",
            field.Type.ToString(),
            field.Required.ToString(CultureInfo.InvariantCulture),
            field.Unique.ToString(CultureInfo.InvariantCulture),
            field.RefCollection ?? string.Empty,
            field.Type == FieldType.Ref ? field.OnDelete.ToString() : string.Empty,
            field.DefaultValue ?? string.Empty,
            field.Searchable.ToString(CultureInfo.InvariantCulture),
            field.Min?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            field.Max?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            field.MinLength?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            field.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            string.Join(";", field.AllowedValues ?? []));

    private static string IndexSignature(IndexDefinition index) =>
        $"{string.Join(";", index.Fields)}:{index.Unique.ToString(CultureInfo.InvariantCulture)}";

    private static string RelationSignature(RelationDefinition relation) =>
        $"{relation.Name}:{relation.TargetCollection}:{relation.LocalField}:{relation.TargetField}:{relation.Many.ToString(CultureInfo.InvariantCulture)}";
}
