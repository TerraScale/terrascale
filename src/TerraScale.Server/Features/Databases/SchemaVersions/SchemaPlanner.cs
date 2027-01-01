using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public static class SchemaPlanner
{
    public static async ValueTask<SchemaPlanOutcome> PlanAsync(
        DocumentEngine engine,
        string engineKey,
        IReadOnlyList<CreateCollectionRequest> template,
        CancellationToken cancellationToken)
    {
        var listed = await engine.ListCollectionsAsync(engineKey, cancellationToken);
        return listed switch
        {
            IReadOnlyList<CollectionDefinition> existing => await PlanAgainstAsync(engine, engineKey, template, existing, cancellationToken),
            StorageFailure failure => new SchemaPlanFailure(failure.Detail),
        };
    }

    public static SchemaPlanOutcome PlanFresh(IReadOnlyList<CreateCollectionRequest> template)
    {
        var creates = new List<SchemaStep>();
        var relations = new List<SchemaStep>();
        var blockers = new List<string>();
        var cycle = OrderCreates([.. template]) switch
        {
            IReadOnlyList<CreateCollectionRequest> ordered => QueueCreates(ordered, creates, relations),
            string blocker => blocker,
        };
        if (cycle is not null)
        {
            blockers.Add(cycle);
        }

        return new SchemaPlan([.. creates, .. relations], blockers, []);
    }

    private static async ValueTask<SchemaPlanOutcome> PlanAgainstAsync(
        DocumentEngine engine,
        string engineKey,
        IReadOnlyList<CreateCollectionRequest> template,
        IReadOnlyList<CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        var current = existing.ToDictionary(static collection => collection.Name, StringComparer.Ordinal);
        var creates = new List<SchemaStep>();
        var fields = new List<SchemaStep>();
        var indexes = new List<SchemaStep>();
        var relations = new List<SchemaStep>();
        var descriptions = new List<SchemaStep>();
        var blockers = new List<string>();
        var notes = new List<string>();

        var missing = template.Where(collection => !current.ContainsKey(collection.Name)).ToArray();
        var cycle = OrderCreates(missing) switch
        {
            IReadOnlyList<CreateCollectionRequest> ordered => QueueCreates(ordered, creates, relations),
            string blocker => blocker,
        };
        if (cycle is not null)
        {
            blockers.Add(cycle);
        }

        foreach (var wanted in template)
        {
            if (!current.TryGetValue(wanted.Name, out var actual))
            {
                continue;
            }

            if (actual.Mode != wanted.Mode)
            {
                blockers.Add($"collection '{wanted.Name}' is {actual.Mode}; the template requires {wanted.Mode}. Changing a collection's mode needs a manual migration.");
                continue;
            }

            if (wanted.SearchUndeclared is { } search && search != (actual.SearchUndeclared ?? true))
            {
                blockers.Add($"Collection '{wanted.Name}' has different search settings. Changing search coverage requires rebuilding the collection.");
                continue;
            }

            var failure = await CompareFieldsAsync(engine, engineKey, wanted, actual, fields, blockers, notes, cancellationToken);
            if (failure is { } planFailure)
            {
                return planFailure;
            }

            if (wanted.Description is { } description && description != (actual.Description ?? string.Empty))
            {
                descriptions.Add(new SetDescriptionStep(wanted.Name, description, actual.Description ?? string.Empty));
            }

            CompareIndexes(wanted, actual, indexes, blockers, notes);
            CompareRelations(wanted, actual, relations, blockers, notes);
        }

        var declared = template.Select(static collection => collection.Name).ToHashSet(StringComparer.Ordinal);
        notes.AddRange(existing.Where(collection => !declared.Contains(collection.Name)).Select(static collection => $"collection '{collection.Name}' is not in the template and stays unchanged."));
        return new SchemaPlan([.. creates, .. fields, .. indexes, .. relations, .. descriptions], blockers, notes);
    }

    private static async ValueTask<SchemaPlanFailure?> CompareFieldsAsync(
        DocumentEngine engine,
        string engineKey,
        CreateCollectionRequest wanted,
        CollectionDefinition actual,
        List<SchemaStep> steps,
        List<string> blockers,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var present = actual.Fields.ToDictionary(static field => field.Name, StringComparer.Ordinal);
        foreach (var field in wanted.Fields ?? [])
        {
            if (present.TryGetValue(field.Name, out var existing))
            {
                if (Differences(existing, field) is { Length: > 0 } difference)
                {
                    blockers.Add($"field '{wanted.Name}.{field.Name}' differs ({difference}). Changing an existing field needs a manual migration.");
                }

                continue;
            }

            if (!field.Required || field.DefaultValue is not null)
            {
                steps.Add(new AddFieldStep(wanted.Name, field));
                continue;
            }

            var counted = await CountMissingAsync(engine, engineKey, actual, field.Name, cancellationToken);
            var failure = counted switch
            {
                long count => Block(blockers, $"new required field '{wanted.Name}.{field.Name}' needs a defaultValue because '{wanted.Name}' already exists ({count.ToString(CultureInfo.InvariantCulture)} document(s) have no value). Add a defaultValue or make the field optional."),
                SchemaPlanFailure planFailure => planFailure,
            };
            if (failure is { } stop)
            {
                return stop;
            }
        }

        var wantedNames = (wanted.Fields ?? []).Select(static field => field.Name).ToHashSet(StringComparer.Ordinal);
        notes.AddRange(actual.Fields.Where(field => !wantedNames.Contains(field.Name)).Select(field => $"field '{wanted.Name}.{field.Name}' is not in the template and stays unchanged."));
        return null;
    }

    private static string? QueueCreates(IReadOnlyList<CreateCollectionRequest> ordered, List<SchemaStep> creates, List<SchemaStep> relations)
    {
        foreach (var collection in ordered)
        {
            creates.Add(new CreateCollectionStep(collection with { Relations = [] }));
            relations.AddRange((collection.Relations ?? []).Select(relation => (SchemaStep)new AddRelationStep(collection.Name, relation)));
        }

        return null;
    }

    private static SchemaPlanFailure? Block(List<string> blockers, string blocker)
    {
        blockers.Add(blocker);
        return null;
    }

    private readonly union CountMissingOutcome(long, SchemaPlanFailure);

    private static async ValueTask<CountMissingOutcome> CountMissingAsync(
        DocumentEngine engine,
        string engineKey,
        CollectionDefinition actual,
        string field,
        CancellationToken cancellationToken)
    {
        if (actual.Mode == CollectionMode.Hybrid)
        {
            var filtered = await engine.CountDocumentsAsync(
                engineKey,
                actual.Name,
                new FilterNode(FilterOperator.IsNull, field, JsonSerializer.SerializeToElement(true, ServerJson.Options)),
                cancellationToken);
            var resolved = filtered switch
            {
                long count => (CountMissingOutcome?)count,
                CollectionNotFound => 0L,
                EngineValidationFailure => null,
                StorageFailure failure => new SchemaPlanFailure(failure.Detail),
            };
            if (resolved is { } done)
            {
                return done;
            }
        }

        var total = await engine.CountDocumentsAsync(engineKey, actual.Name, cancellationToken: cancellationToken);
        return total switch
        {
            long count => count,
            CollectionNotFound => 0L,
            EngineValidationFailure invalid => new SchemaPlanFailure(invalid.Message),
            StorageFailure failure => new SchemaPlanFailure(failure.Detail),
        };
    }

    private static void CompareIndexes(CreateCollectionRequest wanted, CollectionDefinition actual, List<SchemaStep> steps, List<string> blockers, List<string> notes)
    {
        var present = actual.Indexes.ToDictionary(static index => index.Name, StringComparer.Ordinal);
        foreach (var index in wanted.Indexes ?? [])
        {
            if (!present.TryGetValue(index.Name, out var existing))
            {
                steps.Add(new CreateIndexStep(wanted.Name, index));
                continue;
            }

            if (existing.Unique != index.Unique || !existing.Fields.SequenceEqual(index.Fields, StringComparer.Ordinal))
            {
                blockers.Add($"index '{wanted.Name}.{index.Name}' differs from the template. Drop and recreate it after review.");
            }
        }

        var wantedNames = (wanted.Indexes ?? []).Select(static index => index.Name).ToHashSet(StringComparer.Ordinal);
        notes.AddRange(actual.Indexes.Where(index => !wantedNames.Contains(index.Name)).Select(index => $"index '{wanted.Name}.{index.Name}' is not in the template and stays unchanged."));
    }

    private static void CompareRelations(CreateCollectionRequest wanted, CollectionDefinition actual, List<SchemaStep> steps, List<string> blockers, List<string> notes)
    {
        var present = actual.Relations.ToDictionary(static relation => relation.Name, StringComparer.Ordinal);
        foreach (var relation in wanted.Relations ?? [])
        {
            if (!present.TryGetValue(relation.Name, out var existing))
            {
                steps.Add(new AddRelationStep(wanted.Name, relation));
                continue;
            }

            if (existing != relation)
            {
                blockers.Add($"relation '{wanted.Name}.{relation.Name}' differs from the template. Drop and recreate it after review.");
            }
        }

        var wantedNames = (wanted.Relations ?? []).Select(static relation => relation.Name).ToHashSet(StringComparer.Ordinal);
        notes.AddRange(actual.Relations.Where(relation => !wantedNames.Contains(relation.Name)).Select(relation => $"relation '{wanted.Name}.{relation.Name}' is not in the template and stays unchanged."));
    }

    private static string Differences(FieldDefinition actual, FieldDefinition wanted)
    {
        var differences = new List<string>();
        Compare(differences, "type", actual.Type, wanted.Type);
        Compare(differences, "required", actual.Required, wanted.Required);
        Compare(differences, "unique", actual.Unique, wanted.Unique);
        Compare(differences, "refCollection", actual.RefCollection, wanted.RefCollection);
        if (actual.Type == FieldType.Ref || wanted.Type == FieldType.Ref)
        {
            Compare(differences, "onDelete", actual.OnDelete, wanted.OnDelete);
        }

        Compare(differences, "defaultValue", actual.DefaultValue, wanted.DefaultValue);
        Compare(differences, "searchable", actual.Searchable, wanted.Searchable);
        Compare(differences, "min", actual.Min, wanted.Min);
        Compare(differences, "max", actual.Max, wanted.Max);
        Compare(differences, "minLength", actual.MinLength, wanted.MinLength);
        Compare(differences, "maxLength", actual.MaxLength, wanted.MaxLength);
        if (!(actual.AllowedValues ?? []).SequenceEqual(wanted.AllowedValues ?? [], StringComparer.Ordinal) || (actual.AllowedValues is null) != (wanted.AllowedValues is null))
        {
            differences.Add("allowedValues");
        }

        return string.Join(", ", differences);
    }

    private static void Compare<T>(List<string> differences, string name, T actual, T wanted)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, wanted))
        {
            differences.Add($"{name} {Format(actual)} -> {Format(wanted)}");
        }
    }

    private static string Format<T>(T value) =>
        value switch
        {
            null => "unset",
            bool flag => flag ? "true" : "false",
            T other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? "unset",
        };

    private readonly union OrderCreatesOutcome(IReadOnlyList<CreateCollectionRequest>, string);

    private static OrderCreatesOutcome OrderCreates(CreateCollectionRequest[] missing) =>
        CollectionOrder.TargetsFirst([.. missing.OrderBy(static collection => collection.Name, StringComparer.Ordinal)]) switch
        {
            IReadOnlyList<CreateCollectionRequest> ordered => new OrderCreatesOutcome(ordered),
            CollectionCircle circle => DescribeCircle(circle),
        };

    private static string DescribeCircle(CollectionCircle circle) =>
        $"collections {string.Join(", ", circle.Names.Select(static name => $"'{name}'"))} reference each other through ref fields. Publish them across two template versions, adding the cyclic ref field in the second.";

    public static string? WarnAboutCircle(IReadOnlyList<CreateCollectionRequest> template) =>
        CollectionOrder.TargetsFirst(template) switch
        {
            IReadOnlyList<CreateCollectionRequest> => null,
            CollectionCircle { Names: var names } => $"A new database cannot start from this version: the references between {string.Join(", ", names.SkipLast(1).Select(static name => $"'{name}'"))} and '{names[^1]}' form a circle.",
        };

    public static string Describe(SchemaStep step) =>
        step switch
        {
            CreateCollectionStep create => $"create {create.Request.Mode.ToString().ToLowerInvariant()} collection '{create.Request.Name}' with {(create.Request.Fields ?? []).Count} field(s) and {(create.Request.Indexes ?? []).Count} index(es)",
            AddFieldStep add => $"add {(add.Field.Required ? "required " : string.Empty)}{(add.Field.Unique ? "unique " : string.Empty)}{add.Field.Type} field '{add.Collection}.{add.Field.Name}'{(add.Field.DefaultValue is null ? string.Empty : " with a default value")}",
            CreateIndexStep index => $"create {(index.Index.Unique ? "unique " : string.Empty)}index '{index.Collection}.{index.Index.Name}' on {string.Join(", ", index.Index.Fields)}",
            SetDescriptionStep set => $"update the description of '{set.Collection}'",
            AddRelationStep relation => $"add relation '{relation.Collection}.{relation.Relation.Name}' to '{relation.Relation.TargetCollection}'",
        };

    public static async ValueTask<ApplySchemaStepsOutcome> ApplyAsync(
        DocumentEngine engine,
        string engineKey,
        IReadOnlyList<SchemaStep> steps,
        CancellationToken cancellationToken)
    {
        var touched = new SortedSet<string>(StringComparer.Ordinal);
        var created = CreatedTogether(steps);
        if (created.Count > 0 && await CreateTogetherAsync(engine, engineKey, created, cancellationToken) is { } refused)
        {
            return new SchemaStepFailed($"create {created.Count.ToString(CultureInfo.InvariantCulture)} collection(s) together", refused);
        }

        touched.UnionWith(created.Keys);
        foreach (var step in steps)
        {
            if (step is CreateCollectionStep || step is AddRelationStep relate && created.ContainsKey(relate.Collection))
            {
                continue;
            }

            var error = await ApplyStepAsync(engine, engineKey, step, cancellationToken);
            if (error is not null)
            {
                return new SchemaStepFailed(Describe(step), error);
            }

            touched.Add(step switch
            {
                CreateCollectionStep create => create.Request.Name,
                AddFieldStep add => add.Collection,
                CreateIndexStep index => index.Collection,
                SetDescriptionStep set => set.Collection,
                AddRelationStep relation => relation.Collection,
            });
        }

        return new SchemaStepsApplied([.. touched]);
    }

    private static OrderedDictionary<string, CreateCollectionRequest> CreatedTogether(IReadOnlyList<SchemaStep> steps)
    {
        var relations = steps
            .Select(static step => step is AddRelationStep add ? add : null)
            .OfType<AddRelationStep>()
            .ToLookup(static add => add.Collection, static add => add.Relation, StringComparer.Ordinal);
        var created = new OrderedDictionary<string, CreateCollectionRequest>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (step is CreateCollectionStep create)
            {
                created.Add(create.Request.Name, create.Request with { Relations = [.. relations[create.Request.Name]] });
            }
        }

        return created;
    }

    private static async ValueTask<string?> CreateTogetherAsync(
        DocumentEngine engine,
        string engineKey,
        OrderedDictionary<string, CreateCollectionRequest> collections,
        CancellationToken cancellationToken) =>
        await engine.CreateSchemaAsync(engineKey, [.. collections.Values], cancellationToken) switch
        {
            CollectionsCreated => null,
            CollectionAlreadyExists exists => $"Collection '{exists.Name}' already exists.",
            EngineValidationFailure invalid => invalid.Message,
            StorageFailure failure => failure.Detail,
        };

    private static async ValueTask<string?> ApplyStepAsync(DocumentEngine engine, string engineKey, SchemaStep step, CancellationToken cancellationToken) =>
        step switch
        {
            CreateCollectionStep create => await engine.CreateCollectionAsync(engineKey, create.Request, cancellationToken) switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure invalid => invalid.Message,
                StorageFailure failure => failure.Detail,
            },
            AddFieldStep add => Altered(await engine.AddFieldAsync(engineKey, add.Collection, add.Field, cancellationToken)),
            CreateIndexStep index => Altered(await engine.CreateIndexAsync(
                engineKey,
                index.Collection,
                new CreateIndexRequest(index.Index.Name, index.Index.Fields, index.Index.Unique),
                cancellationToken)),
            SetDescriptionStep set => Altered(await engine.SetCollectionDescriptionAsync(
                engineKey, set.Collection, new SetCollectionDescriptionRequest(set.Description, set.Expected), cancellationToken)),
            AddRelationStep relation => Altered(await engine.AddRelationAsync(engineKey, relation.Collection, relation.Relation, cancellationToken)),
        };

    private static string? Altered(AlterCollectionOutcome outcome) =>
        outcome switch
        {
            CollectionDefinition => null,
            CollectionNotFound missing => $"Collection '{missing.Name}' was not found.",
            EngineValidationFailure invalid => invalid.Message,
            UniqueConstraintFailure unique => $"Existing documents violate the unique constraint: {unique.Detail}",
            ForeignKeyFailure foreignKey => $"Existing documents violate the reference: {foreignKey.Detail}",
            StorageFailure failure => failure.Detail,
        };
}
