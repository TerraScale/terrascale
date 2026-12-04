using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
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
[JsonSerializable(typeof(OpLogEntry))]
[JsonSerializable(typeof(IReadOnlyList<OpLogEntry>))]
[JsonSerializable(typeof(List<OpLogEntry>))]
[JsonSerializable(typeof(CommittedOpBatch))]
[JsonSerializable(typeof(PeerCursor))]
[JsonSerializable(typeof(IReadOnlyList<PeerCursor>))]
[JsonSerializable(typeof(DatabaseReplicationSummary))]
[JsonSerializable(typeof(ApplyRemoteBatchResult))]
[JsonSerializable(typeof(DocumentSnapshotPayload))]
[JsonSerializable(typeof(CollectionAddFieldPayload))]
[JsonSerializable(typeof(CollectionAddRelationPayload))]
[JsonSerializable(typeof(IndexCreatePayload))]
[JsonSerializable(typeof(IndexDropPayload))]
[JsonSerializable(typeof(CollectionDropPayload))]
[JsonSerializable(typeof(DocumentDeletePayload))]
public partial class EngineJsonContext : JsonSerializerContext;

public readonly record struct JsonParseFailed(string Message);

public readonly union ParseJsonOutcome(JsonElement, JsonParseFailed);

public readonly union ParseCollectionSchemaOutcome(CollectionDefinition, JsonParseFailed);

internal readonly union ParseDocumentSnapshotOutcome(DocumentSnapshotPayload, JsonParseFailed);

internal readonly union ParseCollectionAddFieldOutcome(CollectionAddFieldPayload, JsonParseFailed);

internal readonly union ParseCollectionAddRelationOutcome(CollectionAddRelationPayload, JsonParseFailed);

internal readonly union ParseIndexCreateOutcome(IndexCreatePayload, JsonParseFailed);

internal readonly union ParseIndexDropOutcome(IndexDropPayload, JsonParseFailed);

internal readonly union ParseCollectionDropOutcome(CollectionDropPayload, JsonParseFailed);

internal readonly union ParseDocumentDeleteOutcome(DocumentDeletePayload, JsonParseFailed);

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

    public static string SerializeDocumentSnapshot(DocumentSnapshotPayload payload) =>
        JsonSerializer.Serialize(payload, EngineJsonContext.Default.DocumentSnapshotPayload);

    public static string SerializeCollectionAddField(CollectionAddFieldPayload payload) =>
        JsonSerializer.Serialize(payload, EngineJsonContext.Default.CollectionAddFieldPayload);

    public static string SerializeCollectionAddRelation(CollectionAddRelationPayload payload) =>
        JsonSerializer.Serialize(payload, EngineJsonContext.Default.CollectionAddRelationPayload);

    public static string SerializeIndexCreate(IndexCreatePayload payload) =>
        JsonSerializer.Serialize(payload, EngineJsonContext.Default.IndexCreatePayload);

    public static string SerializeIndexDrop(IndexDropPayload payload) =>
        JsonSerializer.Serialize(payload, EngineJsonContext.Default.IndexDropPayload);

    public static string SerializeCollectionDrop(CollectionDropPayload payload) =>
        JsonSerializer.Serialize(payload, EngineJsonContext.Default.CollectionDropPayload);

    public static string SerializeDocumentDelete(DocumentDeletePayload payload) =>
        JsonSerializer.Serialize(payload, EngineJsonContext.Default.DocumentDeletePayload);

    public static ParseDocumentSnapshotOutcome ParseDocumentSnapshot(string json) =>
        TryDeserialize(
            json,
            EngineJsonContext.Default.DocumentSnapshotPayload,
            static p => p is { Id: not null, CreatedAt: not null, UpdatedAt: not null, Data: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionAddFieldOutcome ParseCollectionAddField(string json) =>
        TryDeserialize(
            json,
            EngineJsonContext.Default.CollectionAddFieldPayload,
            static p => p is { Collection: not null, Field.Name: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionAddRelationOutcome ParseCollectionAddRelation(string json) =>
        TryDeserialize(
            json,
            EngineJsonContext.Default.CollectionAddRelationPayload,
            static p => p is { Collection: not null, Relation: { Name: not null, TargetCollection: not null, LocalField: not null, TargetField: not null } },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseIndexCreateOutcome ParseIndexCreate(string json) =>
        TryDeserialize(
            json,
            EngineJsonContext.Default.IndexCreatePayload,
            static p => p is { Collection: not null, Index.Name: not null, Index.Fields: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseIndexDropOutcome ParseIndexDrop(string json) =>
        TryDeserialize(
            json,
            EngineJsonContext.Default.IndexDropPayload,
            static p => p is { Collection: not null, IndexName: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionDropOutcome ParseCollectionDrop(string json) =>
        TryDeserialize(
            json,
            EngineJsonContext.Default.CollectionDropPayload,
            static p => p is { Collection: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseDocumentDeleteOutcome ParseDocumentDelete(string json) =>
        TryDeserialize(
            json,
            EngineJsonContext.Default.DocumentDeletePayload,
            static p => p is { Id: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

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

    private static bool TryDeserialize<T>(
        string json,
        JsonTypeInfo<T> typeInfo,
        Func<T, bool> isComplete,
        [NotNullWhen(true)] out T? value,
        out string error)
        where T : class
    {
        try
        {
            var parsed = JsonSerializer.Deserialize(json, typeInfo);
            if (parsed is not null && isComplete(parsed))
            {
                value = parsed;
                error = string.Empty;
                return true;
            }
            value = null;
            error = $"{typeInfo.Type.Name} JSON was null or incomplete.";
            return false;
        }
        catch (JsonException ex)
        {
            value = null;
            error = ex.Message;
            return false;
        }
    }
}
