using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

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

internal readonly union ParseDdlEpochOutcome(DdlEpochPayload, JsonParseFailed);

internal readonly union ParseCollectionDropFieldOutcome(CollectionDropFieldPayload, JsonParseFailed);

internal readonly union ParseCollectionDropRelationOutcome(CollectionDropRelationPayload, JsonParseFailed);

internal readonly union ParseDocumentDeleteOutcome(DocumentDeletePayload, JsonParseFailed);

internal readonly union ParseDatabaseDeleteOutcome(DatabaseDeletePayload, JsonParseFailed);

internal static class EngineJson
{
    private const int MaxRetainedBufferCapacity = 65536;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _writerBuffer;

    public static readonly JsonElement NullElement = ParseStatic("null"u8);

    public static readonly JsonElement TrueElement = ParseStatic("true"u8);

    public static readonly JsonElement FalseElement = ParseStatic("false"u8);

    public static readonly JsonElement EmptyObjectElement = ParseStatic("{}"u8);

    public static readonly JsonElement EmptyArrayElement = ParseStatic("[]"u8);

    public static readonly JsonWriterOptions FastWriterOptions = new() { SkipValidation = true };

    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static readonly JsonElement Null = NullElement;

    public static ArrayBufferWriter<byte> AcquireBuffer()
    {
        var buffer = _writerBuffer;
        if (buffer is null)
        {
            return new ArrayBufferWriter<byte>(512);
        }

        _writerBuffer = null;
        buffer.ResetWrittenCount();
        return buffer;
    }

    public static void ReleaseBuffer(ArrayBufferWriter<byte> buffer)
    {
        if (buffer.Capacity <= MaxRetainedBufferCapacity)
        {
            buffer.ResetWrittenCount();
            _writerBuffer = buffer;
        }
    }

    public static JsonElement CloneNormalized(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => NullElement,
        JsonValueKind.True => TrueElement,
        JsonValueKind.False => FalseElement,
        _ => element.Clone(),
    };

    public static JsonElement NormalizeDetached(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => NullElement,
        JsonValueKind.True => TrueElement,
        JsonValueKind.False => FalseElement,
        _ => element,
    };

    public static JsonElement ParseStandalone(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        return JsonElement.ParseValue(ref reader);
    }

    private static JsonElement ParseStatic(ReadOnlySpan<byte> utf8) =>
        ParseStandalone(utf8);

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

    public static string StampDdlEpoch(string payload, CollectionEpoch epoch)
    {
        var stamp = JsonSerializer.Serialize(new DdlEpochPayload(epoch, true), Options);
        return payload.Length > 2 && payload[^1] == '}' ? $"{payload.AsSpan(0, payload.Length - 1)},{stamp.AsSpan(1)}" : stamp;
    }

    public static ParseDdlEpochOutcome ParseDdlEpoch(string json) =>
        TryDeserialize<DdlEpochPayload>(
            json,
            static _ => true,
            out var value,
            out var error)
            ? value
            : new JsonParseFailed(error);

    public static string SerializeObject(IReadOnlyDictionary<string, JsonElement> fields)
    {
        if (fields.Count == 0)
        {
            return "{}";
        }

        var buffer = AcquireBuffer();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, FastWriterOptions))
            {
                writer.WriteStartObject();
                foreach (var kvp in fields)
                {
                    writer.WritePropertyName(kvp.Key);
                    kvp.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    private static readonly IReadOnlyDictionary<string, JsonElement> NoData = new Dictionary<string, JsonElement>();

    public static DocumentSnapshotJson SerializeDocumentSnapshot(DocumentSnapshotPayload payload) =>
        SerializeDocumentSnapshot(payload.Id, payload.CreatedAt, payload.UpdatedAt, payload.Data);

    public static DocumentSnapshotJson SerializeDocumentSnapshot(
        string id,
        string createdAt,
        string updatedAt,
        IReadOnlyDictionary<string, JsonElement> data)
    {
        var buffer = AcquireBuffer();
        try
        {
            int dataStart;
            int dataEnd;
            using (var writer = new Utf8JsonWriter(buffer, FastWriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, id);
                writer.WriteString("createdAt"u8, createdAt);
                writer.WriteString("updatedAt"u8, updatedAt);
                writer.WritePropertyName("data"u8);
                writer.Flush();
                dataStart = buffer.WrittenCount;
                writer.WriteStartObject();
                foreach (var kvp in data)
                {
                    writer.WritePropertyName(kvp.Key);
                    kvp.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
                writer.Flush();
                dataEnd = buffer.WrittenCount;
                writer.WriteEndObject();
            }

            return new DocumentSnapshotJson(Encoding.UTF8.GetString(buffer.WrittenSpan), dataEnd - dataStart);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

    public static long DocumentValueBytes(DocumentSnapshotPayload payload, DocumentSnapshotJson snapshot) =>
        DocumentValueBytes(payload.Id, payload.CreatedAt, payload.UpdatedAt, snapshot);

    public static long DocumentValueBytes(string id, string createdAt, string updatedAt, DocumentSnapshotJson snapshot) =>
        snapshot.DataBytes
        - EscapeSurplus(snapshot.Json)
        + EscapeSurplus(SerializeDocumentSnapshot(id, createdAt, updatedAt, NoData).Json);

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

    public static void WriteStoredDocument(Utf8JsonWriter writer, StoredDocument doc)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, doc.Id);
        writer.WriteString("createdAt"u8, QueryCompiler.FormatTimestamp(doc.CreatedAt));
        writer.WriteString("updatedAt"u8, QueryCompiler.FormatTimestamp(doc.UpdatedAt));
        foreach (var kvp in doc.Data)
        {
            writer.WritePropertyName(kvp.Key);
            kvp.Value.WriteTo(writer);
        }
        writer.WriteEndObject();
    }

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

    public static string SerializeDocumentDelete(DocumentDeletePayload payload)
    {
        if (payload.Refs is null && Identifiers.IsValidDocumentId(payload.Id))
        {
            return string.Concat("{\"id\":\"", payload.Id, "\"}");
        }

        var buffer = AcquireBuffer();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, payload.Id);
                if (payload.Refs is { } refs)
                {
                    writer.WritePropertyName("refs"u8);
                    writer.WriteStartObject();
                    foreach (var kvp in refs)
                    {
                        writer.WriteString(kvp.Key, kvp.Value);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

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

    public static JsonElement ToElement(object? value)
    {
        switch (value)
        {
            case null:
                return NullElement;
            case bool b:
                return b ? TrueElement : FalseElement;
            case JsonElement e:
                return CloneNormalized(e);
        }

        var buffer = AcquireBuffer();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                switch (value)
                {
                    case string s:
                        writer.WriteStringValue(s);
                        break;
                    case long l:
                        writer.WriteNumberValue(l);
                        break;
                    case int i:
                        writer.WriteNumberValue(i);
                        break;
                    case double d:
                        writer.WriteNumberValue(d);
                        break;
                    default:
                        writer.WriteStringValue(value.ToString() ?? string.Empty);
                        break;
                }
            }

            return ParseStandalone(buffer.WrittenSpan);
        }
        finally
        {
            ReleaseBuffer(buffer);
        }
    }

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
