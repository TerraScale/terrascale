using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CollectionDefinition))]
[JsonSerializable(typeof(IReadOnlyList<CollectionDefinition>))]
[JsonSerializable(typeof(CreateCollectionRequest))]
[JsonSerializable(typeof(AddFieldRequest))]
[JsonSerializable(typeof(AddRelationRequest))]
[JsonSerializable(typeof(CreateIndexRequest))]
[JsonSerializable(typeof(FieldDefinition))]
[JsonSerializable(typeof(IndexDefinition))]
[JsonSerializable(typeof(RelationDefinition))]
[JsonSerializable(typeof(FilterNode))]
[JsonSerializable(typeof(SortSpec))]
[JsonSerializable(typeof(IncludeSpec))]
[JsonSerializable(typeof(QueryRequest))]
[JsonSerializable(typeof(AggregateRequest))]
[JsonSerializable(typeof(AggregateMetric))]
[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(TransactionRequest))]
[JsonSerializable(typeof(TransactionOperation))]
[JsonSerializable(typeof(StoredDocument))]
[JsonSerializable(typeof(QueryResponse))]
[JsonSerializable(typeof(AggregateResponse))]
[JsonSerializable(typeof(TransactionResponse))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, JsonElement>))]
[JsonSerializable(typeof(List<Dictionary<string, JsonElement>>))]
[JsonSerializable(typeof(IReadOnlyList<StoredDocument>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
public partial class EngineJsonContext : JsonSerializerContext;

public readonly record struct JsonParseFailed(string Message);

public readonly union ParseJsonOutcome(JsonElement, JsonParseFailed);

public readonly union ParseCollectionSchemaOutcome(CollectionDefinition, JsonParseFailed);

internal static class EngineJson
{
    public static ParseJsonOutcome ParseElement(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return new JsonParseFailed(ex.Message);
        }
    }

    public static ParseCollectionSchemaOutcome ParseSchema(string json)
    {
        try
        {
            var schema = JsonSerializer.Deserialize(json, EngineJsonContext.Default.CollectionDefinition);
            return schema is not null
                ? schema
                : new JsonParseFailed("Collection schema JSON was null.");
        }
        catch (JsonException ex)
        {
            return new JsonParseFailed(ex.Message);
        }
    }

    public static string SerializeSchema(CollectionDefinition schema) =>
        JsonSerializer.Serialize(schema, EngineJsonContext.Default.CollectionDefinition);

    public static string SerializeObject(IReadOnlyDictionary<string, JsonElement> fields) =>
        JsonSerializer.Serialize(fields, EngineJsonContext.Default.IReadOnlyDictionaryStringJsonElement);

    public static JsonElement ToElement(object? value)
    {
        var bytes = value switch
        {
            null => "null"u8.ToArray(),
            string s => JsonSerializer.SerializeToUtf8Bytes(s, EngineJsonContext.Default.String),
            long l => JsonSerializer.SerializeToUtf8Bytes(l, EngineJsonContext.Default.Int64),
            int i => JsonSerializer.SerializeToUtf8Bytes(i, EngineJsonContext.Default.Int32),
            double d => JsonSerializer.SerializeToUtf8Bytes(d, EngineJsonContext.Default.Double),
            bool b => JsonSerializer.SerializeToUtf8Bytes(b, EngineJsonContext.Default.Boolean),
            JsonElement e => JsonSerializer.SerializeToUtf8Bytes(e, EngineJsonContext.Default.JsonElement),
            _ => JsonSerializer.SerializeToUtf8Bytes(value.ToString() ?? string.Empty, EngineJsonContext.Default.String),
        };
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }
}
