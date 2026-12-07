using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine;

public readonly record struct JsonParseFailed(string Message);

public readonly union ParseJsonOutcome(JsonElement, JsonParseFailed);

public readonly union ParseCollectionSchemaOutcome(CollectionDefinition, JsonParseFailed);

internal readonly union ParseDocumentSnapshotOutcome(DocumentSnapshotPayload, JsonParseFailed);

internal readonly union ParseCollectionAddFieldOutcome(CollectionAddFieldPayload, JsonParseFailed);

internal readonly union ParseCollectionAddRelationOutcome(CollectionAddRelationPayload, JsonParseFailed);

internal readonly union ParseIndexCreateOutcome(IndexCreatePayload, JsonParseFailed);

internal readonly union ParseIndexDropOutcome(IndexDropPayload, JsonParseFailed);

internal readonly union ParseCollectionDropOutcome(CollectionDropPayload, JsonParseFailed);

internal readonly union ParseCollectionDropFieldOutcome(CollectionDropFieldPayload, JsonParseFailed);

internal readonly union ParseCollectionDropRelationOutcome(CollectionDropRelationPayload, JsonParseFailed);

internal readonly union ParseDocumentDeleteOutcome(DocumentDeletePayload, JsonParseFailed);

internal readonly union ParseDatabaseDeleteOutcome(DatabaseDeletePayload, JsonParseFailed);

internal static class EngineJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static readonly JsonElement Null = JsonSerializer.SerializeToElement<object?>(null, Options);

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
            var schema = JsonSerializer.Deserialize<CollectionDefinition>(json, Options);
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
        JsonSerializer.Serialize(schema, Options);

    public static string SerializeObject(IReadOnlyDictionary<string, JsonElement> fields) =>
        JsonSerializer.Serialize(fields, Options);

    public static string SerializeDocumentSnapshot(string id, string createdAt, string updatedAt, string dataJson) =>
        string.Concat(
            [
                "{\"id\":\"",
                JsonEncodedText.Encode(id).Value,
                "\",\"createdAt\":\"",
                JsonEncodedText.Encode(createdAt).Value,
                "\",\"updatedAt\":\"",
                JsonEncodedText.Encode(updatedAt).Value,
                "\",\"data\":",
                dataJson,
                "}",
            ]);

    public static string ConcatObjects(string head, string tail) =>
        tail.Length <= 2 ? head
        : head.Length <= 2 ? tail
        : string.Concat(head.AsSpan(0, head.Length - 1), ",", tail.AsSpan(1));

    public static string SerializeCollectionAddField(CollectionAddFieldPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static string SerializeCollectionAddRelation(CollectionAddRelationPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static string SerializeIndexCreate(IndexCreatePayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static string SerializeIndexDrop(IndexDropPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static string SerializeCollectionDrop(CollectionDropPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static string SerializeCollectionDropField(CollectionDropFieldPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static string SerializeCollectionDropRelation(CollectionDropRelationPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static string SerializeDocumentDelete(DocumentDeletePayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static ParseDocumentSnapshotOutcome ParseDocumentSnapshot(string json) =>
        TryDeserialize<DocumentSnapshotPayload>(
            json,
            static p => p is { Id: not null, CreatedAt: not null, UpdatedAt: not null, Data: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionAddFieldOutcome ParseCollectionAddField(string json) =>
        TryDeserialize<CollectionAddFieldPayload>(
            json,
            static p => p is { Collection: not null, Field.Name: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionAddRelationOutcome ParseCollectionAddRelation(string json) =>
        TryDeserialize<CollectionAddRelationPayload>(
            json,
            static p => p is { Collection: not null, Relation: { Name: not null, TargetCollection: not null, LocalField: not null, TargetField: not null } },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseIndexCreateOutcome ParseIndexCreate(string json) =>
        TryDeserialize<IndexCreatePayload>(
            json,
            static p => p is { Collection: not null, Index.Name: not null, Index.Fields: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseIndexDropOutcome ParseIndexDrop(string json) =>
        TryDeserialize<IndexDropPayload>(
            json,
            static p => p is { Collection: not null, IndexName: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionDropFieldOutcome ParseCollectionDropField(string json) =>
        TryDeserialize<CollectionDropFieldPayload>(
            json,
            static p => p is { Collection: not null, FieldName: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionDropRelationOutcome ParseCollectionDropRelation(string json) =>
        TryDeserialize<CollectionDropRelationPayload>(
            json,
            static p => p is { Collection: not null, RelationName: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseCollectionDropOutcome ParseCollectionDrop(string json) =>
        TryDeserialize<CollectionDropPayload>(
            json,
            static p => p is { Collection: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static ParseDocumentDeleteOutcome ParseDocumentDelete(string json) =>
        TryDeserialize<DocumentDeletePayload>(
            json,
            static p => p is { Id: not null },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static string SerializeDatabaseDelete(DatabaseDeletePayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static ParseDatabaseDeleteOutcome ParseDatabaseDelete(string json) =>
        TryDeserialize<DatabaseDeletePayload>(
            json,
            static p => p is { DatabaseKey.Length: > 0 },
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static JsonElement ToElement(object? value) => value switch
    {
        null => Null,
        string text => JsonSerializer.SerializeToElement(text, Options),
        long whole => JsonSerializer.SerializeToElement(whole, Options),
        int number => JsonSerializer.SerializeToElement(number, Options),
        double real => JsonSerializer.SerializeToElement(real, Options),
        bool flag => JsonSerializer.SerializeToElement(flag, Options),
        JsonElement element => JsonSerializer.SerializeToElement(element, Options),
        _ => JsonSerializer.SerializeToElement(value.ToString() ?? string.Empty, Options),
    };

    private static bool TryDeserialize<T>(
        string json,
        Func<T, bool> isComplete,
        [NotNullWhen(true)] out T? value,
        out string error)
        where T : class
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<T>(json, Options);
            if (parsed is not null && isComplete(parsed))
            {
                value = parsed;
                error = string.Empty;
                return true;
            }
            value = null;
            error = $"{typeof(T).Name} JSON was null or incomplete.";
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
