using System.Buffers;
using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal readonly record struct InvalidTypedDocument(string DocumentId, string Detail);

internal readonly record struct EmptyTypedBody;

internal readonly union TypedDocumentRead<T>(TypedDocument<T>, InvalidTypedDocument, EmptyTypedBody);

internal readonly union TypedPageRead<T>(TypedQueryPage<T>, EmptyTypedBody);

internal readonly union TypedBulkRead<T>(TypedBulkInsertResponse<T>, InvalidTypedDocument, EmptyTypedBody);

internal static class TypedDocumentReader
{
    internal const string NullDataDetail = "Document data deserialized to null.";

    internal const string NonObjectDataDetail = "The document data must be a JSON object.";

    public static TypedDocumentRead<T> ReadDocument<T>(
        ReadOnlySpan<byte> utf8,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var reader = new Utf8JsonReader(utf8);
        reader.Read();
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new EmptyTypedBody();
        }
        byte[]? sharedCopy = null;
        return ReadEntry(ref reader, utf8, ref sharedCopy, useSharedCopy: false, typeInfo, codec);
    }

    public static TypedPageRead<T> ReadQueryPage<T>(
        ReadOnlySpan<byte> utf8,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var reader = new Utf8JsonReader(utf8);
        reader.Read();
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new EmptyTypedBody();
        }
        WireReader.Expect(ref reader, JsonTokenType.StartObject);
        List<TypedDocument<T>>? items = null;
        List<UndecodableDocument>? undecodable = null;
        long total = 0;
        var limit = 0;
        var offset = 0;
        string? nextCursor = null;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("items"u8))
            {
                ReadItems(ref reader, utf8, typeInfo, codec, out items, out undecodable);
            }
            else if (reader.ValueTextEquals("total"u8))
            {
                total = WireReader.Advance(ref reader) == JsonTokenType.Null ? 0 : WireReader.ReadInt64(ref reader);
            }
            else if (reader.ValueTextEquals("limit"u8))
            {
                limit = WireReader.Advance(ref reader) == JsonTokenType.Null ? 0 : checked((int)WireReader.ReadInt64(ref reader));
            }
            else if (reader.ValueTextEquals("offset"u8))
            {
                offset = WireReader.Advance(ref reader) == JsonTokenType.Null ? 0 : checked((int)WireReader.ReadInt64(ref reader));
            }
            else if (reader.ValueTextEquals("nextCursor"u8))
            {
                nextCursor = WireReader.Advance(ref reader) == JsonTokenType.Null ? null : WireReader.ReadString(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        return new TypedQueryPage<T>(items ?? [], total, limit, offset)
        {
            NextCursor = nextCursor,
            Undecodable = undecodable is null ? [] : undecodable,
        };
    }

    public static TypedBulkRead<T> ReadBulkInsert<T>(
        ReadOnlySpan<byte> utf8,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var reader = new Utf8JsonReader(utf8);
        reader.Read();
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new EmptyTypedBody();
        }
        WireReader.Expect(ref reader, JsonTokenType.StartObject);
        List<TypedDocument<T>>? items = null;
        var count = 0;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("items"u8))
            {
                ReadItems(ref reader, utf8, typeInfo, codec, out items, out var undecodable);
                if (undecodable is [var first, ..])
                {
                    return new InvalidTypedDocument(first.Id, first.Detail);
                }
            }
            else if (reader.ValueTextEquals("count"u8))
            {
                count = WireReader.Advance(ref reader) == JsonTokenType.Null ? 0 : checked((int)WireReader.ReadInt64(ref reader));
            }
            else
            {
                reader.Skip();
            }
        }
        return new TypedBulkInsertResponse<T>(items ?? [], count);
    }

    public static T? ReadValue<T>(ReadOnlySpan<byte> utf8, JsonTypeInfo<T> typeInfo, ITerraScaleDocumentCodec<T>? codec)
    {
        var reader = new Utf8JsonReader(utf8);
        if (codec is null)
        {
            return JsonSerializer.Deserialize(ref reader, typeInfo);
        }
        reader.Read();
        if (reader.TokenType == JsonTokenType.Null)
        {
            return default;
        }
        try
        {
            return codec.Read(ref reader);
        }
        catch (InvalidOperationException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
        catch (FormatException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    public static T? ConvertData<T>(
        IReadOnlyDictionary<string, JsonElement> data,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data is LazyJsonObjectDictionary lazy)
        {
            return ReadValue(lazy.Utf8, typeInfo, codec);
        }
        var buffer = SdkBuffers.Rent();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var (name, value) in data)
                {
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return ReadValue(buffer.WrittenSpan, typeInfo, codec);
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    private static TypedDocumentRead<T> ReadEntry<T>(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> utf8,
        ref byte[]? sharedCopy,
        bool useSharedCopy,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec)
    {
        WireReader.Expect(ref reader, JsonTokenType.StartObject);
        string? id = null;
        DateTimeOffset createdAt = default;
        double? score = null;
        DateTimeOffset updatedAt = default;
        var dataStart = -1;
        var dataEnd = -1;
        var dataInvalid = false;
        T? decodedValue = default;
        string? decodeError = null;
        while (WireReader.NextProperty(ref reader))
        {
            if (reader.ValueTextEquals("id"u8))
            {
                WireReader.Advance(ref reader);
                id = WireReader.ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("createdAt"u8))
            {
                WireReader.Advance(ref reader);
                createdAt = WireReader.ReadInstant(ref reader);
            }
            else if (reader.ValueTextEquals("updatedAt"u8))
            {
                WireReader.Advance(ref reader);
                updatedAt = WireReader.ReadInstant(ref reader);
            }
            else if (reader.ValueTextEquals("score"u8))
            {
                score = WireReader.Advance(ref reader) == JsonTokenType.Number ? reader.GetDouble() : null;
            }
            else if (reader.ValueTextEquals("data"u8))
            {
                var token = WireReader.Advance(ref reader);
                if (token == JsonTokenType.Null)
                {
                    dataStart = -1;
                    dataEnd = -1;
                    dataInvalid = false;
                    decodedValue = default;
                    decodeError = null;
                    continue;
                }
                if (token != JsonTokenType.StartObject)
                {
                    dataStart = -1;
                    dataEnd = -1;
                    dataInvalid = true;
                    decodedValue = default;
                    decodeError = null;
                    if (token == JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }
                    continue;
                }
                dataInvalid = false;
                dataStart = checked((int)reader.TokenStartIndex);
                var snapshot = reader;
                try
                {
                    decodedValue = ReadCurrentValue(ref reader, typeInfo, codec);
                    decodeError = null;
                    dataEnd = checked((int)reader.BytesConsumed);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    reader = snapshot;
                    reader.Skip();
                    dataEnd = checked((int)reader.BytesConsumed);
                    decodedValue = default;
                    decodeError = ex.Message;
                }
            }
            else
            {
                reader.Skip();
            }
        }
        if (id is null)
        {
            throw new JsonException("The document is missing its 'id'.");
        }
        if (dataInvalid)
        {
            return new InvalidTypedDocument(id, NonObjectDataDetail);
        }
        if (dataStart < 0)
        {
            return new InvalidTypedDocument(id, NullDataDetail);
        }
        if (decodeError is not null)
        {
            return new InvalidTypedDocument(id, decodeError);
        }
        if (decodedValue is null)
        {
            return new InvalidTypedDocument(id, NullDataDetail);
        }
        ReadOnlyMemory<byte> rawMemory = useSharedCopy
            ? (sharedCopy ??= utf8.ToArray()).AsMemory(dataStart, dataEnd - dataStart)
            : utf8[dataStart..dataEnd].ToArray();
        return new TypedDocument<T>(id, createdAt, updatedAt, decodedValue, new LazyJsonObjectDictionary(rawMemory)) { Score = score };
    }

    private static T? ReadCurrentValue<T>(ref Utf8JsonReader reader, JsonTypeInfo<T> typeInfo, ITerraScaleDocumentCodec<T>? codec)
    {
        if (codec is null)
        {
            return JsonSerializer.Deserialize(ref reader, typeInfo);
        }
        try
        {
            return codec.Read(ref reader);
        }
        catch (InvalidOperationException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
        catch (FormatException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    private static void ReadItems<T>(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> utf8,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec,
        out List<TypedDocument<T>> items,
        out List<UndecodableDocument>? undecodable)
    {
        items = [];
        undecodable = null;
        if (WireReader.Advance(ref reader) == JsonTokenType.Null)
        {
            return;
        }
        WireReader.Expect(ref reader, JsonTokenType.StartArray);
        byte[]? sharedCopy = null;
        while (WireReader.Advance(ref reader) != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                throw new JsonException("The query response contained a null document.");
            }
            switch (ReadEntry(ref reader, utf8, ref sharedCopy, useSharedCopy: true, typeInfo, codec))
            {
                case TypedDocument<T> document:
                    items.Add(document);
                    break;
                case InvalidTypedDocument invalid:
                    (undecodable ??= []).Add(new UndecodableDocument(invalid.DocumentId, invalid.Detail));
                    break;
                case EmptyTypedBody:
                    throw new JsonException("The query response contained a null document.");
            }
        }
    }
}

internal static class WireReader
{
    public static bool NextProperty(ref Utf8JsonReader reader)
    {
        var token = Advance(ref reader);
        if (token == JsonTokenType.EndObject)
        {
            return false;
        }
        if (token != JsonTokenType.PropertyName)
        {
            throw new JsonException($"Expected a property name but found {token}.");
        }
        return true;
    }

    public static JsonTokenType Advance(ref Utf8JsonReader reader)
    {
        reader.Read();
        return reader.TokenType;
    }

    public static void Expect(ref Utf8JsonReader reader, JsonTokenType expected)
    {
        if (reader.TokenType != expected)
        {
            throw new JsonException($"Expected {expected} but found {reader.TokenType}.");
        }
    }

    public static string ReadString(ref Utf8JsonReader reader)
    {
        Expect(ref reader, JsonTokenType.String);
        return reader.GetString() ?? string.Empty;
    }

    public static long ReadInt64(ref Utf8JsonReader reader)
    {
        Expect(ref reader, JsonTokenType.Number);
        return reader.TryGetInt64(out var value)
            ? value
            : throw new JsonException("Expected an integer number.");
    }

    public static DateTimeOffset ReadInstant(ref Utf8JsonReader reader)
    {
        Expect(ref reader, JsonTokenType.String);
        return reader.TryGetDateTimeOffset(out var value)
            ? value
            : throw new JsonException("Expected an ISO 8601 timestamp.");
    }
}

internal sealed class LazyJsonObjectDictionary(ReadOnlyMemory<byte> utf8) : IReadOnlyDictionary<string, JsonElement>
{
    private Dictionary<string, JsonElement>? _items;

    internal ReadOnlySpan<byte> Utf8 => utf8.Span;

    public int Count => Items.Count;

    public IEnumerable<string> Keys => Items.Keys;

    public IEnumerable<JsonElement> Values => Items.Values;

    private Dictionary<string, JsonElement> Items => Volatile.Read(ref _items) ?? Materialize();

    public JsonElement this[string key] => Items[key];

    public bool ContainsKey(string key) => Items.ContainsKey(key);

    public bool TryGetValue(string key, out JsonElement value) => Items.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() => Items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private Dictionary<string, JsonElement> Materialize()
    {
        var reader = new Utf8JsonReader(utf8.Span);
        var root = JsonElement.ParseValue(ref reader);
        var items = new Dictionary<string, JsonElement>(root.GetPropertyCount(), StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            items[property.Name] = property.Value;
        }
        return Interlocked.CompareExchange(ref _items, items, null) ?? items;
    }
}

internal static class SdkBuffers
{
    private const int InitialBytes = 512;

    private const int MaxRetainedBytes = 1 << 20;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? t_buffer;

    public static ArrayBufferWriter<byte> Rent()
    {
        var buffer = t_buffer;
        if (buffer is null)
        {
            return new ArrayBufferWriter<byte>(InitialBytes);
        }
        t_buffer = null;
        return buffer;
    }

    public static void Return(ArrayBufferWriter<byte> buffer)
    {
        if (buffer.Capacity > MaxRetainedBytes)
        {
            return;
        }
        buffer.ResetWrittenCount();
        t_buffer = buffer;
    }
}
