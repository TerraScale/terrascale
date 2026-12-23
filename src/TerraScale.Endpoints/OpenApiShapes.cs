using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

internal static class OpenApiShapes
{
    internal const string FilterNode = "FilterNode";
    internal const string SortSpec = "SortSpec";
    internal const string IncludeSpec = "IncludeSpec";

    private const string FilterDescription = """
        Filter that selects documents, written in shorthand or as a canonical AST.

        **Shorthand** (recommended): each key names a field. A plain value matches by equality and an object applies operators, for example `{"status": "open", "score": {"$gte": 10}, "$or": [{"priority": "high"}, {"pinned": true}]}`. Field operators are `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in`, `notIn`, `contains`, `iContains`, `startsWith`, `endsWith`, `arrayContains`, `isNull`, `exists` and `relation`; the `$` prefix is optional. Combine filters with `$and` and `$or` (arrays of filters), `$not` (one filter) and `$relation` (`{"name": "author", "where": {...}}`).

        **Canonical AST**: `{"op": "Eq", "field": "status", "value": "open"}`. `op` is one of `Eq`, `Neq`, `Gt`, `Gte`, `Lt`, `Lte`, `In`, `NotIn`, `Contains`, `IContains`, `StartsWith`, `EndsWith`, `ArrayContains`, `IsNull`, `Exists`, `And`, `Or`, `Not` and `Relation`. `And`, `Or` and `Not` take `children`; `Relation` takes `relationName` and an optional `relationFilter`. `In` and `NotIn` can take `fields` (1 to 4) instead of `field`, with `value` a list of up to 500 groups, one value per field: `{"op": "In", "fields": ["location", "variant"], "value": [["north", "red"]]}`.
        """;

    private const string SortDescription =
        "Sort key. Use a field name for ascending order or prefix it with `-` for descending order (`\"-createdAt\"`), "
        + "or an object such as `{\"field\": \"createdAt\", \"direction\": \"Desc\"}`.";

    private const string IncludeDescription =
        "Relation to embed in each returned document. Use the relation name (`\"author\"`), or an object to rename, filter, sort, "
        + "limit or nest the related documents, such as `{\"relation\": \"comments\", \"sort\": [\"-createdAt\"], \"limit\": 5}`.";

    private static readonly Dictionary<string, string> ArrayExamples = new(StringComparer.Ordinal)
    {
        [SortSpec] = """["-createdAt"]""",
        [IncludeSpec] = """["author"]""",
    };

    internal static JsonNode? ArrayExample(string shape) =>
        ArrayExamples.TryGetValue(shape, out var example) ? JsonNode.Parse(example) : null;

    internal static void Apply(OpenApiDocument document)
    {
        var schemas = (document.Components ??= new OpenApiComponents()).Schemas ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
        var rewriter = new Rewriter(document);
        foreach (var (name, schema) in schemas)
        {
            if (OpenApiSchemaConventions.Shape(schema) is { } shape)
            {
                rewriter.Used.Add(shape);
            }
            else if (schema is OpenApiSchema concrete)
            {
                rewriter.Visit(concrete, name);
            }
        }

        foreach (var operation in TerraScaleOpenApi.Operations(document))
        {
            foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
            {
                parameter.Schema = rewriter.Rewrite(parameter.Schema, null);
            }

            foreach (var media in operation.RequestBody?.Content?.Values.OfType<OpenApiMediaType>() ?? [])
            {
                media.Schema = rewriter.Rewrite(media.Schema, null);
            }

            foreach (var response in operation.Responses?.Values.OfType<OpenApiResponse>() ?? [])
            {
                foreach (var media in response.Content?.Values.OfType<OpenApiMediaType>() ?? [])
                {
                    media.Schema = rewriter.Rewrite(media.Schema, null);
                }
            }
        }

        Install(document, schemas, rewriter.Used);
        RelaxResponseOnly(document, schemas, rewriter.Collapsed);
    }

    private static void Install(OpenApiDocument document, IDictionary<string, IOpenApiSchema> schemas, HashSet<string> used)
    {
        if (used.Contains(IncludeSpec))
        {
            used.Add(FilterNode);
            used.Add(SortSpec);
        }

        if (used.Contains(FilterNode))
        {
            schemas[FilterNode] = FilterNodeSchema();
        }

        if (used.Contains(SortSpec))
        {
            schemas[SortSpec] = SortSpecSchema();
        }

        if (used.Contains(IncludeSpec))
        {
            schemas[IncludeSpec] = IncludeSpecSchema(document);
        }
    }

    private static void RelaxResponseOnly(OpenApiDocument document, IDictionary<string, IOpenApiSchema> schemas, List<CollapsedProperty> collapsed)
    {
        if (collapsed.Count == 0)
        {
            return;
        }

        var requestReachable = RequestComponents(document, schemas);
        foreach (var property in collapsed)
        {
            if (!requestReachable.Contains(property.Component))
            {
                property.Owner.Required?.Remove(property.Name);
            }
        }
    }

    private static HashSet<string> RequestComponents(OpenApiDocument document, IDictionary<string, IOpenApiSchema> schemas)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IOpenApiSchema>();
        foreach (var operation in TerraScaleOpenApi.Operations(document))
        {
            foreach (var parameter in operation.Parameters ?? [])
            {
                Push(pending, parameter.Schema);
            }

            foreach (var media in operation.RequestBody?.Content?.Values ?? [])
            {
                Push(pending, media.Schema);
            }
        }

        while (pending.TryPop(out var schema))
        {
            if (!seen.Add(schema))
            {
                continue;
            }

            if (schema is OpenApiSchemaReference { Reference.Id: { } id })
            {
                if (names.Add(id) && schemas.TryGetValue(id, out var target))
                {
                    pending.Push(target);
                }

                continue;
            }

            foreach (var child in Children(schema))
            {
                pending.Push(child);
            }
        }

        return names;
    }

    private static void Push(Stack<IOpenApiSchema> pending, IOpenApiSchema? schema)
    {
        if (schema is not null)
        {
            pending.Push(schema);
        }
    }

    private static IEnumerable<IOpenApiSchema> Children(IOpenApiSchema schema)
    {
        foreach (var property in schema.Properties?.Values ?? [])
        {
            yield return property;
        }

        foreach (var nested in (schema.OneOf ?? []).Concat(schema.AnyOf ?? []).Concat(schema.AllOf ?? []))
        {
            yield return nested;
        }

        if (schema.Items is { } items)
        {
            yield return items;
        }

        if (schema.AdditionalProperties is { } additional)
        {
            yield return additional;
        }

        if (schema.Not is { } not)
        {
            yield return not;
        }
    }

    private static OpenApiSchema FilterNodeSchema() => new()
    {
        Type = JsonSchemaType.Object,
        Description = FilterDescription,
        AdditionalProperties = new OpenApiSchema(),
        Examples = [JsonNode.Parse("""{"status":"open","score":{"$gte":10}}""")!],
    };

    private static OpenApiSchema SortSpecSchema() => new()
    {
        Description = SortDescription,
        OneOf =
        [
            new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                MinLength = 1,
                Description = "Field name, optionally prefixed with `-` for descending or `+` for ascending order.",
                Examples = [JsonValue.Create("-createdAt")],
            },
            new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Required = new HashSet<string>(StringComparer.Ordinal) { "field" },
                Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                {
                    ["field"] = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, Description = "Field to sort by." },
                    ["direction"] = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Enum = [JsonValue.Create("Asc"), JsonValue.Create("Desc")],
                        Default = JsonValue.Create("Asc"),
                        Description = "Sort direction.",
                    },
                },
                Examples = [JsonNode.Parse("""{"field":"createdAt","direction":"Desc"}""")!],
            },
        ],
        Examples = [JsonValue.Create("-createdAt")],
    };

    private static OpenApiSchema IncludeSpecSchema(OpenApiDocument document) => new()
    {
        Description = IncludeDescription,
        OneOf =
        [
            new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                MinLength = 1,
                Description = "Name of a relation defined on the collection.",
                Examples = [JsonValue.Create("author")],
            },
            new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Required = new HashSet<string>(StringComparer.Ordinal) { "relation" },
                Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                {
                    ["relation"] = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, Description = "Name of a relation defined on the collection." },
                    ["as"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Property that holds the related documents. Defaults to the relation name." },
                    ["where"] = new OpenApiSchemaReference(FilterNode, document),
                    ["sort"] = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchemaReference(SortSpec, document), Description = "Order of the related documents." },
                    ["limit"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Maximum related documents to embed." },
                    ["include"] = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchemaReference(IncludeSpec, document), Description = "Relations to embed in each related document." },
                },
                Examples = [JsonNode.Parse("""{"relation":"comments","sort":["-createdAt"],"limit":5}""")!],
            },
        ],
        Examples = [JsonValue.Create("author")],
    };

    private readonly record struct CollapsedProperty(string Component, OpenApiSchema Owner, string Name);

    private sealed class Rewriter(OpenApiDocument document)
    {
        private readonly HashSet<OpenApiSchema> seen = new(ReferenceEqualityComparer.Instance);

        internal HashSet<string> Used { get; } = new(StringComparer.Ordinal);

        internal List<CollapsedProperty> Collapsed { get; } = [];

        internal IOpenApiSchema? Rewrite(IOpenApiSchema? schema, string? component)
        {
            if (OpenApiSchemaConventions.Shape(schema) is { } shape)
            {
                Used.Add(shape);
                return new OpenApiSchemaReference(shape, document);
            }

            if (schema is OpenApiSchema concrete)
            {
                Visit(concrete, component);
            }

            return schema;
        }

        internal void Visit(OpenApiSchema schema, string? component)
        {
            if (!seen.Add(schema))
            {
                return;
            }

            if (schema.Properties is { } properties)
            {
                foreach (var name in properties.Keys.ToArray())
                {
                    var value = Rewrite(properties[name], component);
                    if (NullableReference(value) is { } reference)
                    {
                        value = reference;
                        if (component is not null)
                        {
                            Collapsed.Add(new CollapsedProperty(component, schema, name));
                        }
                    }

                    properties[name] = value!;
                }
            }

            schema.Items = Rewrite(schema.Items, component);
            schema.AdditionalProperties = Rewrite(schema.AdditionalProperties, component);
            schema.Not = Rewrite(schema.Not, component);
            RewriteAll(schema.OneOf, component);
            RewriteAll(schema.AnyOf, component);
            RewriteAll(schema.AllOf, component);
        }

        private void RewriteAll(IList<IOpenApiSchema>? schemas, string? component)
        {
            for (var i = 0; i < (schemas?.Count ?? 0); i++)
            {
                schemas![i] = Rewrite(schemas[i], component)!;
            }
        }

        private static OpenApiSchemaReference? NullableReference(IOpenApiSchema? schema)
        {
            if (schema is not OpenApiSchema { Type: null, OneOf: [var first, var second] } wrapper
                || wrapper.Properties is { Count: > 0 }
                || wrapper.Default is not null)
            {
                return null;
            }

            var reference = first is OpenApiSchema { Type: JsonSchemaType.Null } ? second as OpenApiSchemaReference
                : second is OpenApiSchema { Type: JsonSchemaType.Null } ? first as OpenApiSchemaReference
                : null;
            if (reference is not null && wrapper.Description is { Length: > 0 } description)
            {
                reference.Description ??= description;
            }

            return reference;
        }
    }
}
