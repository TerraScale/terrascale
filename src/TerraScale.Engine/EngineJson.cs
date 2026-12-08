using System.Diagnostics.CodeAnalysis;
using System.Text;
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

internal readonly record struct DocumentSnapshotJson(string Json, long DataBytes);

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

    private static readonly IReadOnlyDictionary<string, JsonElement> NoData = new Dictionary<string, JsonElement>();

    private static readonly int NoDataBytes = Encoding.UTF8.GetByteCount(SerializeObject(NoData));

    public static DocumentSnapshotJson SerializeDocumentSnapshot(DocumentSnapshotPayload payload)
    {
        var json = JsonSerializer.Serialize(payload, Options);
        var envelopeBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(payload with { Data = NoData }, Options)) - NoDataBytes;
        return new DocumentSnapshotJson(json, Encoding.UTF8.GetByteCount(json) - envelopeBytes);
    }

    public static long DocumentValueBytes(DocumentSnapshotPayload payload, DocumentSnapshotJson snapshot) =>
        snapshot.DataBytes - EscapeSurplus(snapshot.Json) + EscapeSurplus(JsonSerializer.Serialize(payload with { Data = NoData }, Options));

    private static long EscapeSurplus(string json)
    {
        long surplus = 0;
        var at = json.IndexOf('\\');
        while (at >= 0)
        {
            var step = 2;
            if (json[at + 1] == 'u')
            {
                var unit = EscapedUnit(json, at);
                var paired = char.IsHighSurrogate(unit) && at + 12 <= json.Length && json[at + 6] == '\\' && json[at + 7] == 'u' && char.IsLowSurrogate(EscapedUnit(json, at + 6));
                surplus += paired ? 8 : 6 - RequiredBytes(unit);
                step = paired ? 12 : 6;
            }

            at = json.IndexOf('\\', at + step);
        }

        return surplus;
    }

    private static char EscapedUnit(string json, int at) =>
        (char)((HexDigit(json[at + 2]) << 12) | (HexDigit(json[at + 3]) << 8) | (HexDigit(json[at + 4]) << 4) | HexDigit(json[at + 5]));

    private static int HexDigit(char digit) => digit <= '9' ? digit - '0' : (digit | ' ') - 'a' + 10;

    private static int RequiredBytes(char unit) => unit switch
    {
        '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' => 2,
        < ' ' => 6,
        _ when char.IsSurrogate(unit) => 6,
        < '\u0080' => 1,
        < '\u0800' => 2,
        _ => 3,
    };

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
