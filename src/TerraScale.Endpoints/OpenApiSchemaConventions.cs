using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

internal static class OpenApiSchemaConventions
{
    internal const string ShapeKey = "terrascale-shape";

    private const string IntegerPattern = "^-?(?:0|[1-9]\\d*)$";
    private const string NumberPattern = "^-?(?:0|[1-9]\\d*)(?:\\.\\d+)?(?:[eE][+-]?\\d+)?$";
    private const string TerraScaleNamespace = "TerraScale.";
    private const string BulkInsertRequest = "BulkInsertRequest";
    private const string BulkInsertDocuments = "documents";
    private const int MaxBulkInsertDocuments = 10_000;

    private static readonly HashSet<string> Shapes = new(StringComparer.Ordinal)
    {
        OpenApiShapes.FilterNode,
        OpenApiShapes.SortSpec,
        OpenApiShapes.IncludeSpec,
    };

    private static readonly Dictionary<string, string> RequestExamples = new(StringComparer.Ordinal)
    {
        ["QueryRequest"] = """{"where":{"status":"open","score":{"$gte":10}},"sort":["-createdAt"],"select":["title","status","score"],"limit":20}""",
        ["SearchRequest"] = """{"query":"openapi","where":{"status":"open"},"limit":10}""",
        ["AggregateRequest"] = """{"where":{"status":"open"},"groupBy":["status"],"metrics":[{"as":"count","function":"Count"},{"as":"avg_score","function":"Avg","field":"score"}]}""",
        ["VectorSearchRequest"] = """{"field":"embedding","vector":[0.12,-0.48,0.86],"where":{"status":"open"},"limit":10}""",
        ["BulkInsertRequest"] = """{"documents":[{"title":"Ship OpenAPI","status":"open","score":12},{"title":"Polish Scalar","status":"open","score":8}]}""",
        ["BulkUpdateRequest"] = """{"where":{"status":"open","score":{"$lt":10}},"set":{"status":"done"}}""",
        ["BulkDeleteRequest"] = """{"where":{"status":"done"}}""",
        ["TransactionRequest"] = """{"operations":[{"op":"Create","collection":"tasks","data":{"title":"Ship OpenAPI","status":"open"}},{"op":"Upsert","collection":"tasks","id":"release-notes","data":{"title":"Write release notes","status":"open"}}]}""",
        ["CreateCollectionRequest"] = """{"name":"tasks","mode":"Schema","fields":[{"name":"title","type":"Text","required":true,"searchable":true},{"name":"status","type":"Text","allowedValues":["open","done"]},{"name":"score","type":"Whole","min":0}],"indexes":[{"name":"tasks_status","fields":["status"]}]}""",
        ["LiveRequestBody"] = """{"queries":{"open":{"collection":"tasks","where":{"status":"open"},"sort":["-createdAt"],"limit":20}}}""",
    };

    internal static void Apply(OpenApiSchema schema, OpenApiSchemaTransformerContext context)
    {
        CleanNumber(schema);
        var typeInfo = context.JsonTypeInfo;
        if (Shape(typeInfo.Type) is { } shape)
        {
            Mark(schema, shape);
        }
        else if (typeInfo is { Kind: JsonTypeInfoKind.Enumerable, ElementType: { } elementType } && Shape(elementType) is { } itemShape)
        {
            schema.Items ??= new OpenApiSchema();
            if (schema.Items is OpenApiSchema items)
            {
                Mark(items, itemShape);
            }

            if (OpenApiShapes.ArrayExample(itemShape) is { } arrayExample)
            {
                schema.Examples ??= [arrayExample];
            }
        }

        if (OwnName(typeInfo.Type) is { } name && RequestExamples.TryGetValue(name, out var example))
        {
            schema.Examples ??= [JsonNode.Parse(example)!];
        }

        switch (OwnName(typeInfo.Type))
        {
            case "QueueDelivery":
                schema.Required?.Remove("group");
                break;
            case "QueueMessageInfo":
                schema.Required?.Remove("group");
                schema.Required?.Remove("dueAt");
                schema.Required?.Remove("expiresAt");
                schema.Required?.Remove("lastError");
                schema.Required?.Remove("deadReason");
                break;
            case "QueueStats":
                schema.Required?.Remove("oldestReadyAt");
                schema.Required?.Remove("oldestExpiredLeaseAt");
                schema.Required?.Remove("lastReceivedAt");
                break;
        }

        if (context.JsonPropertyInfo is { Name: BulkInsertDocuments } property && OwnName(property.DeclaringType) is BulkInsertRequest)
        {
            schema.Items = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Description = "A JSON object document. Include `id` to choose its id.",
                AdditionalProperties = new OpenApiSchema(),
            };
            schema.MinItems = 1;
            schema.MaxItems = MaxBulkInsertDocuments;
            schema.Examples = [JsonNode.Parse("""[{"title":"Ship OpenAPI","status":"open"}]""")!];
        }
    }

    internal static string? Shape(IOpenApiSchema? schema) =>
        schema is OpenApiSchema { Metadata: { } metadata } && metadata.TryGetValue(ShapeKey, out var shape) ? shape as string : null;

    private static void Mark(OpenApiSchema schema, string shape) =>
        (schema.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal))[ShapeKey] = shape;

    private static void CleanNumber(OpenApiSchema schema)
    {
        if (schema is { Type: { } type, Pattern: IntegerPattern or NumberPattern }
            && (type & JsonSchemaType.String) != 0
            && (type & (JsonSchemaType.Integer | JsonSchemaType.Number)) != 0)
        {
            schema.Type = type & ~JsonSchemaType.String;
            schema.Pattern = null;
        }
    }

    private static string? Shape(Type type) => OwnName(type) is { } name && Shapes.Contains(name) ? name : null;

    private static string? OwnName(Type type) =>
        type.Namespace?.StartsWith(TerraScaleNamespace, StringComparison.Ordinal) == true ? type.Name : null;
}
