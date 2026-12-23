using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

internal sealed class LiveWorld(
    int seed,
    IReadOnlyDictionary<string, CreateCollectionRequest> shapes,
    IReadOnlyDictionary<string, IReadOnlyList<string>> stored)
{
    public static readonly string[] Collections = ["c0", "c1", "c2", "c3", "c4"];
    public static readonly string[] Ids = ["i0", "i1", "i2", "i3", "i4", "i5", "i6", "i7", "i8", "i9"];

    private const int QueryCount = 32;

    private static readonly string[] LooseFields = ["n", "t", "j", "up_id", "x"];
    private static readonly string[] SortFields = ["n", "t", "j.a", "createdAt", "updatedAt", "id"];

    private static readonly OnDeleteAction[] DeleteActions =
        [OnDeleteAction.Cascade, OnDeleteAction.SetNull, OnDeleteAction.Restrict, OnDeleteAction.Restrict];

    private readonly Random _random = new(seed);

    public bool Chance(double share) => _random.NextDouble() < share;

    public int Below(int limit) => _random.Next(limit);

    public T Pick<T>(IReadOnlyList<T> items) => items[_random.Next(items.Count)];

    public string StoredId(string collection) =>
        stored.TryGetValue(collection, out var ids) && ids.Count > 0 && Chance(0.8) ? Pick(ids) : Pick(Ids);

    public CreateCollectionRequest Shape(string name)
    {
        var index = Array.IndexOf(Collections, name);
        var mode = Pick<CollectionMode>([CollectionMode.Schemaless, CollectionMode.Schema, CollectionMode.Hybrid]);
        var fields = new List<FieldDefinition>();
        if (mode != CollectionMode.Schemaless)
        {
            fields.Add(new FieldDefinition("n", FieldType.Whole, Unique: Chance(0.25)));
            fields.Add(new FieldDefinition("t", FieldType.Text, Searchable: Chance(0.3)));
            fields.Add(new FieldDefinition("j", FieldType.Json));
            if (index > 0 && Chance(0.8))
            {
                fields.Add(new FieldDefinition("up_id", FieldType.Ref, RefCollection: Collections[Below(index)], OnDelete: Pick(DeleteActions)));
            }

            if (Chance(0.3))
            {
                fields.Add(new FieldDefinition("near", FieldType.Ref, RefCollection: Chance(0.5) || index == 0 ? name : Collections[Below(index)], OnDelete: Pick(DeleteActions)));
            }
        }

        RelationDefinition[] relations = Chance(0.5) && Collections[Below(index + 1)] is var target && (target == name || AcceptsText(target))
            ? [new RelationDefinition("r0", target, "id", "t", Many: true)]
            : [];
        IndexDefinition[] indexes = Chance(0.3) ? [new IndexDefinition("ix_" + name, ["n"])] : [];
        return new CreateCollectionRequest(name, mode, fields, indexes, relations);
    }

    private bool AcceptsText(string collection) =>
        shapes[collection] is var shape && (shape.Mode != CollectionMode.Schema || (shape.Fields ?? []).Any(static field => field.Name == "t"));

    public JsonElement Body(string collection, bool partial)
    {
        var declared = (shapes[collection].Fields ?? []).ToDictionary(static field => field.Name, StringComparer.Ordinal);
        IEnumerable<string> names = declared.Count > 0 ? declared.Keys : LooseFields;
        var text = new StringBuilder("{");
        foreach (var name in names)
        {
            if (Chance(partial ? 0.35 : 0.85))
            {
                text.Append(text.Length > 1 ? "," : string.Empty).Append('"').Append(name).Append("\":").Append(Value(name, declared.GetValueOrDefault(name)));
            }
        }

        if (text.Length == 1)
        {
            text.Append("\"n\":").Append(Value("n", declared.GetValueOrDefault("n")));
        }

        return EngineHelpers.ParseElement(text.Append('}').ToString());
    }

    public FilterNode Filter(string collection, int depth)
    {
        var roll = Below(100);
        if (depth > 0 && roll < 20)
        {
            return new FilterNode(Chance(0.5) ? FilterOperator.And : FilterOperator.Or, Children: [Filter(collection, depth - 1), Filter(collection, depth - 1)]);
        }

        if (depth > 0 && roll < 27)
        {
            return new FilterNode(FilterOperator.Not, Children: [Filter(collection, depth - 1)]);
        }

        if (depth > 0 && roll < 50 && Relations(collection) is { Count: > 0 } relations)
        {
            var (relation, target) = Pick(relations);
            return new FilterNode(FilterOperator.Relation, RelationName: relation, RelationFilter: Chance(0.7) ? Filter(target, depth - 1) : null);
        }

        return Below(8) switch
        {
            0 => new FilterNode(FilterOperator.Eq, "n", Number(5)),
            1 => new FilterNode(FilterOperator.Gte, "n", Number(5)),
            2 => new FilterNode(FilterOperator.Eq, "t", Text(Pick(Ids))),
            3 => new FilterNode(FilterOperator.In, "id", EngineHelpers.ParseElement($"[\"{Pick(Ids)}\",\"{Pick(Ids)}\",\"{Pick(Ids)}\"]")),
            4 => new FilterNode(FilterOperator.IsNull, Pick<string>(["n", "t", "up_id", "j.a"]), EngineHelpers.ParseElement(Chance(0.5) ? "true" : "false")),
            5 => new FilterNode(FilterOperator.Eq, "j.a", Number(4)),
            6 => new FilterNode(Chance(0.7) ? FilterOperator.In : FilterOperator.NotIn, Fields: ["n", "t"], Value: EngineHelpers.ParseElement(
                $"[[{Below(5).ToString(CultureInfo.InvariantCulture)},\"{Pick(Ids)}\"],[{Below(5).ToString(CultureInfo.InvariantCulture)},\"{Pick(Ids)}\"],[{Below(5).ToString(CultureInfo.InvariantCulture)},\"{Pick(Ids)}\"]]")),
            _ => new FilterNode(FilterOperator.Lt, Pick<string>(["n", "j.a"]), Number(5)),
        };
    }

    public IReadOnlyDictionary<string, LiveQuerySpec> Queries()
    {
        var specs = new Dictionary<string, LiveQuerySpec>(QueryCount, StringComparer.Ordinal);
        for (var i = 0; i < QueryCount; i++)
        {
            specs["q" + i.ToString(CultureInfo.InvariantCulture)] = Query(Pick(Collections));
        }

        return specs;
    }

    private LiveQuerySpec Query(string collection)
    {
        var roll = Below(100);
        if (roll < 12)
        {
            return new LiveQuerySpec(collection, DocumentId: Pick(Ids), Include: Includes(collection, 2));
        }

        if (roll < 17)
        {
            return new LiveQuerySpec(collection, Aggregate: new AggregateRequest(
                Chance(0.5) ? Filter(collection, 1) : null, Chance(0.5) ? ["n"] : null, [new AggregateMetric("c", AggregateFunction.Count)]));
        }

        var sort = Enumerable.Range(0, Below(3)).Select(_ => new SortSpec(Pick(SortFields), Chance(0.5) ? SortDirection.Asc : SortDirection.Desc)).ToArray();
        var query = new QueryRequest(
            Chance(0.75) ? Filter(collection, 3) : null,
            sort.Length == 0 ? null : sort,
            Includes(collection, 2),
            Select: Chance(0.15) ? [Pick<string>(["n", "t", "j.a", "id"])] : null,
            Limit: Chance(0.6) ? 1 + Below(5) : 50,
            Offset: Chance(0.1) ? Below(3) : 0,
            IncludeTotal: Chance(0.5));
        return new LiveQuerySpec(collection, Query: query, IncludeTotal: Chance(0.4));
    }

    private List<IncludeSpec>? Includes(string collection, int depth)
    {
        var relations = Relations(collection);
        if (relations.Count == 0 || !Chance(0.35))
        {
            return null;
        }

        var (relation, target) = Pick(relations);
        return [new IncludeSpec(relation, null, Chance(0.3) ? Filter(target, 1) : null, Chance(0.4) ? [new SortSpec("n")] : null, Chance(0.4) ? 1 + Below(3) : null, depth > 1 ? Includes(target, depth - 1) : null)];
    }

    private List<(string Name, string Target)> Relations(string collection)
    {
        var shape = shapes[collection];
        var relations = (shape.Relations ?? []).Select(static relation => (relation.Name, relation.TargetCollection)).ToList();
        foreach (var field in shape.Fields ?? [])
        {
            if (field.RefCollection is { } target)
            {
                relations.Add((field.Name == "up_id" ? "up" : field.Name, target));
            }
        }

        return relations;
    }

    private string Value(string name, FieldDefinition? field) => name switch
    {
        "n" => Chance(0.1) ? "null" : Below(field?.Unique == true ? 16 : 5).ToString(CultureInfo.InvariantCulture),
        "j" => $"{{\"a\":{Below(4).ToString(CultureInfo.InvariantCulture)}}}",
        "x" or "y" => Below(3).ToString(CultureInfo.InvariantCulture),
        _ when field?.RefCollection is { } target => Chance(0.15) ? "null" : $"\"{StoredId(target)}\"",
        _ => Chance(0.12) ? "null" : $"\"{Pick(Ids)}\"",
    };

    private JsonElement Number(int limit) => EngineHelpers.ParseElement(Below(limit).ToString(CultureInfo.InvariantCulture));

    private static JsonElement Text(string value) => EngineHelpers.ParseElement($"\"{value}\"");
}
