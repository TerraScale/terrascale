using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Live;

public static class LiveDependencyAnalyzer
{
    private const int MaxWalkDepth = 32;
    private const int MaxWalkNodes = 4096;

    public static HashSet<string> Analyze(LiveQuerySpec spec, IReadOnlyDictionary<string, CollectionDefinition> schemas)
    {
        var collected = new HashSet<string>(StringComparer.Ordinal);
        Collect(spec, schemas, collected);
        CloseOverDeleteActions(collected, schemas);
        return collected;
    }

    public static HashSet<string> AnalyzeBatch(IEnumerable<LiveQuerySpec> specs, IReadOnlyDictionary<string, CollectionDefinition> schemas)
    {
        var collected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            Collect(spec, schemas, collected);
        }

        CloseOverDeleteActions(collected, schemas);
        return collected;
    }

    private static void Collect(LiveQuerySpec? spec, IReadOnlyDictionary<string, CollectionDefinition> schemas, HashSet<string> collected)
    {
        if (spec is null || string.IsNullOrWhiteSpace(spec.Collection))
        {
            return;
        }

        collected.Add(spec.Collection);
        if (!schemas.TryGetValue(spec.Collection, out var root))
        {
            return;
        }

        var budget = MaxWalkNodes;
        var walk = new Walk(schemas, collected);
        walk.Filter(root, spec.Query?.Where, 0, ref budget);
        walk.Filter(root, spec.Search?.Where, 0, ref budget);
        walk.Filter(root, spec.Aggregate?.Where, 0, ref budget);
        walk.Includes(root, spec.Query?.Include, 0, ref budget);
        walk.Includes(root, spec.Search?.Include, 0, ref budget);
        walk.Includes(root, spec.Include, 0, ref budget);
    }

    private static void CloseOverDeleteActions(HashSet<string> collected, IReadOnlyDictionary<string, CollectionDefinition> schemas)
    {
        var pending = new Queue<string>(collected);
        while (pending.TryDequeue(out var name))
        {
            if (!schemas.TryGetValue(name, out var schema))
            {
                continue;
            }

            for (var i = 0; i < schema.Fields.Count; i++)
            {
                var field = schema.Fields[i];
                if (field.Type == FieldType.Ref
                    && field.OnDelete is OnDeleteAction.Cascade or OnDeleteAction.SetNull
                    && field.RefCollection is { Length: > 0 } parent
                    && collected.Add(parent))
                {
                    pending.Enqueue(parent);
                }
            }
        }
    }

    private readonly record struct Walk(IReadOnlyDictionary<string, CollectionDefinition> Schemas, HashSet<string> Collected)
    {
        public void Filter(CollectionDefinition schema, FilterNode? node, int depth, ref int budget)
        {
            if (node is null || depth > MaxWalkDepth || --budget < 0)
            {
                return;
            }

            if (node.Op == FilterOperator.Relation && !string.IsNullOrWhiteSpace(node.RelationName))
            {
                if (Resolve(schema, node.RelationName) is { } target)
                {
                    Filter(target, node.RelationFilter, depth + 1, ref budget);
                }
            }

            if (node.Children is not { } children)
            {
                return;
            }

            for (var i = 0; i < children.Count; i++)
            {
                Filter(schema, children[i], depth + 1, ref budget);
            }
        }

        public void Includes(CollectionDefinition schema, IReadOnlyList<IncludeSpec>? includes, int depth, ref int budget)
        {
            if (includes is null || depth > MaxWalkDepth)
            {
                return;
            }

            for (var i = 0; i < includes.Count; i++)
            {
                if (includes[i] is not { } include || string.IsNullOrWhiteSpace(include.Relation) || --budget < 0)
                {
                    continue;
                }

                if (Resolve(schema, include.Relation) is { } target)
                {
                    Filter(target, include.Where, depth + 1, ref budget);
                    Includes(target, include.Include, depth + 1, ref budget);
                }
            }
        }

        private CollectionDefinition? Resolve(CollectionDefinition schema, string relationName) =>
            QueryCompiler.ResolveRelation(schema, relationName, Schemas) switch
            {
                ResolvedRelation rel => Track(rel.TargetCollection),
                QueryCompileError => TrackUnresolved(schema, relationName),
            };

        private CollectionDefinition? Track(string collection)
        {
            Collected.Add(collection);
            return Schemas.TryGetValue(collection, out var target) ? target : null;
        }

        private CollectionDefinition? TrackUnresolved(CollectionDefinition schema, string relationName)
        {
            for (var i = 0; i < schema.Relations.Count; i++)
            {
                if (schema.Relations[i].Name == relationName && Identifiers.IsValidName(schema.Relations[i].TargetCollection))
                {
                    Collected.Add(schema.Relations[i].TargetCollection);
                }
            }

            for (var i = 0; i < schema.Fields.Count; i++)
            {
                if (schema.Fields[i] is { Type: FieldType.Ref, RefCollection: { } target } field
                    && (field.Name == relationName || InferredRelationName(field.Name) == relationName)
                    && Identifiers.IsValidName(target))
                {
                    Collected.Add(target);
                }
            }

            if (Identifiers.IsValidName(relationName))
            {
                Collected.Add(relationName);
            }

            return null;
        }

        private static string InferredRelationName(string fieldName) =>
            fieldName.EndsWith("Id", StringComparison.Ordinal) && fieldName.Length > 2
                ? fieldName[..^2]
                : fieldName.EndsWith("_id", StringComparison.Ordinal) && fieldName.Length > 3
                    ? fieldName[..^3]
                    : fieldName;
    }
}
