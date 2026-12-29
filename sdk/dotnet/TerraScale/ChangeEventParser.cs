using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal sealed class ChangeEventParser
{
    private readonly record struct UnknownField;

    private readonly record struct SeqField;

    private readonly record struct HlcField;

    private readonly record struct OpIdField;

    private readonly record struct OriginNodeField;

    private readonly record struct EventTypeField;

    private readonly record struct DatabaseField;

    private readonly record struct CollectionField;

    private readonly record struct DocumentIdField;

    private readonly record struct DocumentField;

    private readonly record struct TimestampField;

    private readonly record struct ReasonField;

    private readonly record struct LastEventIdField;

    private readonly record struct DocumentOmittedField;

    private readonly union WireField(
        UnknownField,
        SeqField,
        HlcField,
        OpIdField,
        OriginNodeField,
        EventTypeField,
        DatabaseField,
        CollectionField,
        DocumentIdField,
        DocumentField,
        TimestampField,
        ReasonField,
        LastEventIdField,
        DocumentOmittedField);

    private RecentString _originNode;
    private RecentString _eventType;
    private RecentString _database;
    private RecentString _collection;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public ChangeParseOutcome Parse(ServerSentEvent sse, string? fallbackId)
    {
        var data = sse.DataUtf8.Span;
        return TryParseEvent(sse, data, fallbackId, out var parsed)
            ? parsed
            : ServerSentEventReader.ToChangeEvent(sse, data, fallbackId);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool TryParseTyped<T>(
        ServerSentEvent sse,
        string? fallbackId,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec,
        out CollectionChangeEvent<T>? typed,
        out string? deserializationError,
        out string? parseError)
    {
        var data = sse.DataUtf8.Span;
        if (TryParseEventTyped(sse, data, fallbackId, typeInfo, codec, out typed, out deserializationError))
        {
            parseError = null;
            return true;
        }
        var outcome = ServerSentEventReader.ToChangeEvent(sse, data, fallbackId);
        return outcome switch
        {
            CollectionChangeEvent raw => BuildTypedFallback(raw, typeInfo, codec, out typed, out deserializationError, out parseError),
            ChangeParseFailed failed => FailTyped(failed.Message, out typed, out deserializationError, out parseError),
        };
    }

    private static bool BuildTypedFallback<T>(
        CollectionChangeEvent raw,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec,
        out CollectionChangeEvent<T>? typed,
        out string? deserializationError,
        out string? parseError)
    {
        var document = default(T);
        deserializationError = null;
        if (raw.Document is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } element)
        {
            try
            {
                document = TypedDocumentReader.ReadValue(System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(element), typeInfo, codec);
            }
            catch (JsonException ex)
            {
                deserializationError = $"Document '{raw.DocumentId}' in event '{raw.EventId}' does not match {typeof(T).Name}: {ex.Message}";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                deserializationError = $"Document '{raw.DocumentId}' in event '{raw.EventId}' could not be converted to {typeof(T).Name}: {ex.GetType().Name}: {ex.Message}";
            }
        }
        typed = new CollectionChangeEvent<T>(raw, document) { DeserializationError = deserializationError };
        parseError = null;
        return true;
    }

    private static bool FailTyped<T>(
        string message,
        out CollectionChangeEvent<T>? typed,
        out string? deserializationError,
        out string? parseError)
    {
        typed = null;
        deserializationError = null;
        parseError = message;
        return false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool TryParseEvent(ServerSentEvent sse, ReadOnlySpan<byte> data, string? fallbackId, out CollectionChangeEvent? parsed)
    {
        parsed = null;
        try
        {
            var reader = new Utf8JsonReader(data);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }
            long seq = 0;
            long hlc = 0;
            string? opId = null;
            string? originNode = null;
            string? wireEventType = null;
            string? database = null;
            string? collection = null;
            string? documentId = null;
            JsonElement? document = null;
            DateTimeOffset? timestamp = null;
            string? reason = null;
            string? lastEventId = null;
            string? documentOmitted = null;
            var seen = 0;
            while (true)
            {
                if (!reader.Read())
                {
                    return false;
                }
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName || reader.ValueIsEscaped)
                {
                    return false;
                }
                var field = PropertyField(reader.ValueSpan);
                var flag = FieldFlag(field);
                if (!reader.Read() || (seen & flag) != 0)
                {
                    return false;
                }
                seen |= flag;
                var ok = field switch
                {
                    UnknownField => Skip(ref reader),
                    SeqField => TryInt64(ref reader, out seq),
                    HlcField => TryInt64(ref reader, out hlc),
                    OpIdField => TryString(ref reader, out opId),
                    OriginNodeField => _originNode.TryRead(ref reader, out originNode),
                    EventTypeField => _eventType.TryRead(ref reader, out wireEventType),
                    DatabaseField => _database.TryRead(ref reader, out database),
                    CollectionField => _collection.TryRead(ref reader, out collection),
                    DocumentIdField => TryString(ref reader, out documentId),
                    DocumentField => TryDocument(ref reader, out document),
                    TimestampField => TryTimestamp(ref reader, out timestamp),
                    ReasonField => TryString(ref reader, out reason),
                    LastEventIdField => TryString(ref reader, out lastEventId),
                    DocumentOmittedField => TryString(ref reader, out documentOmitted),
                };
                if (!ok)
                {
                    return false;
                }
            }
            if (reader.Read())
            {
                return false;
            }
            parsed = BuildEvent(sse, fallbackId, seq, hlc, opId, originNode, wireEventType, database, collection, documentId, document, timestamp, reason, lastEventId, documentOmitted);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool TryParseEventTyped<T>(
        ServerSentEvent sse,
        ReadOnlySpan<byte> data,
        string? fallbackId,
        JsonTypeInfo<T> typeInfo,
        ITerraScaleDocumentCodec<T>? codec,
        out CollectionChangeEvent<T>? typed,
        out string? deserializationError)
    {
        typed = null;
        deserializationError = null;
        try
        {
            var reader = new Utf8JsonReader(data);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }
            long seq = 0;
            long hlc = 0;
            string? opId = null;
            string? originNode = null;
            string? wireEventType = null;
            string? database = null;
            string? collection = null;
            string? documentId = null;
            JsonElement? document = null;
            T? decoded = default;
            Exception? decodeFailure = null;
            DateTimeOffset? timestamp = null;
            string? reason = null;
            string? lastEventId = null;
            string? documentOmitted = null;
            var seen = 0;
            while (true)
            {
                if (!reader.Read())
                {
                    return false;
                }
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName || reader.ValueIsEscaped)
                {
                    return false;
                }
                var field = PropertyField(reader.ValueSpan);
                var flag = FieldFlag(field);
                if (!reader.Read() || (seen & flag) != 0)
                {
                    return false;
                }
                seen |= flag;
                if (field is DocumentField)
                {
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        document = null;
                        continue;
                    }
                    var docStart = checked((int)reader.TokenStartIndex);
                    var snapshot = reader;
                    try
                    {
                        decoded = codec is not null
                            ? codec.Read(ref reader)
                            : JsonSerializer.Deserialize(ref reader, typeInfo);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        reader = snapshot;
                        reader.Skip();
                        decodeFailure = ex;
                    }
                    var docEnd = checked((int)reader.BytesConsumed);
                    document = JsonElement.Parse(data.Slice(docStart, docEnd - docStart));
                    continue;
                }
                var ok = field switch
                {
                    UnknownField => Skip(ref reader),
                    SeqField => TryInt64(ref reader, out seq),
                    HlcField => TryInt64(ref reader, out hlc),
                    OpIdField => TryString(ref reader, out opId),
                    OriginNodeField => _originNode.TryRead(ref reader, out originNode),
                    EventTypeField => _eventType.TryRead(ref reader, out wireEventType),
                    DatabaseField => _database.TryRead(ref reader, out database),
                    CollectionField => _collection.TryRead(ref reader, out collection),
                    DocumentIdField => TryString(ref reader, out documentId),
                    DocumentField => true,
                    TimestampField => TryTimestamp(ref reader, out timestamp),
                    ReasonField => TryString(ref reader, out reason),
                    LastEventIdField => TryString(ref reader, out lastEventId),
                    DocumentOmittedField => TryString(ref reader, out documentOmitted),
                };
                if (!ok)
                {
                    return false;
                }
            }
            if (reader.Read())
            {
                return false;
            }
            var raw = BuildEvent(sse, fallbackId, seq, hlc, opId, originNode, wireEventType, database, collection, documentId, document, timestamp, reason, lastEventId, documentOmitted);
            if (decodeFailure is not null)
            {
                deserializationError = decodeFailure is JsonException or FormatException or InvalidOperationException
                    ? $"Document '{raw.DocumentId}' in event '{raw.EventId}' does not match {typeof(T).Name}: {decodeFailure.Message}"
                    : $"Document '{raw.DocumentId}' in event '{raw.EventId}' could not be converted to {typeof(T).Name}: {decodeFailure.GetType().Name}: {decodeFailure.Message}";
            }
            typed = new CollectionChangeEvent<T>(raw, decoded) { DeserializationError = deserializationError };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static CollectionChangeEvent BuildEvent(
        ServerSentEvent sse,
        string? fallbackId,
        long seq,
        long hlc,
        string? opId,
        string? originNode,
        string? wireEventType,
        string? database,
        string? collection,
        string? documentId,
        JsonElement? document,
        DateTimeOffset? timestamp,
        string? reason,
        string? lastEventId,
        string? documentOmitted)
    {
        var eventType = sse.EventType is { Length: > 0 } named && named != "message" ? named : wireEventType ?? "message";
        var overflow = string.Equals(eventType, ChangeEventTypes.Overflow, StringComparison.Ordinal);
        var eventId = (overflow ? lastEventId ?? sse.Id : sse.Id) ?? fallbackId ?? string.Empty;
        if (seq == 0 || hlc == 0)
        {
            var (idSeq, idHlc) = ServerSentEventReader.ParseEventId(eventId);
            if (seq == 0)
            {
                seq = idSeq;
            }
            if (hlc == 0)
            {
                hlc = idHlc;
            }
        }
        return new CollectionChangeEvent(
            eventId,
            seq,
            hlc,
            opId ?? string.Empty,
            originNode ?? string.Empty,
            eventType,
            database ?? string.Empty,
            collection ?? string.Empty,
            documentId ?? string.Empty,
            document is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } validDoc ? validDoc : null,
            timestamp ?? DateTimeOffset.MinValue,
            overflow ? reason ?? string.Empty : null)
        {
            DocumentOmitted = documentOmitted is { Length: > 0 } omitted ? omitted : null,
        };
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static WireField PropertyField(ReadOnlySpan<byte> name) => name.Length switch
    {
        3 when name.SequenceEqual("seq"u8) => new SeqField(),
        3 when name.SequenceEqual("hlc"u8) => new HlcField(),
        4 when name.SequenceEqual("opId"u8) => new OpIdField(),
        6 when name.SequenceEqual("reason"u8) => new ReasonField(),
        8 when name.SequenceEqual("database"u8) => new DatabaseField(),
        8 when name.SequenceEqual("document"u8) => new DocumentField(),
        9 when name.SequenceEqual("eventType"u8) => new EventTypeField(),
        9 when name.SequenceEqual("timestamp"u8) => new TimestampField(),
        10 when name.SequenceEqual("originNode"u8) => new OriginNodeField(),
        10 when name.SequenceEqual("collection"u8) => new CollectionField(),
        10 when name.SequenceEqual("documentId"u8) => new DocumentIdField(),
        11 when name.SequenceEqual("lastEventId"u8) => new LastEventIdField(),
        15 when name.SequenceEqual("documentOmitted"u8) => new DocumentOmittedField(),
        _ => new UnknownField(),
    };

    private static int FieldFlag(WireField field) => field switch
    {
        UnknownField => 0,
        SeqField => 1 << 0,
        HlcField => 1 << 1,
        OpIdField => 1 << 2,
        OriginNodeField => 1 << 3,
        EventTypeField => 1 << 4,
        DatabaseField => 1 << 5,
        CollectionField => 1 << 6,
        DocumentIdField => 1 << 7,
        DocumentField => 1 << 8,
        TimestampField => 1 << 9,
        ReasonField => 1 << 10,
        LastEventIdField => 1 << 11,
        DocumentOmittedField => 1 << 12,
    };

    private static bool Skip(ref Utf8JsonReader reader)
    {
        reader.Skip();
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static bool TryInt64(ref Utf8JsonReader reader, out long value)
    {
        value = 0;
        return reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out value);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static bool TryString(ref Utf8JsonReader reader, out string? value)
    {
        value = null;
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return true;
            case JsonTokenType.String:
                value = reader.GetString();
                return true;
            default:
                return false;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static bool TryDocument(ref Utf8JsonReader reader, out JsonElement? value)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            value = null;
            return true;
        }
        value = JsonElement.ParseValue(ref reader);
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static bool TryTimestamp(ref Utf8JsonReader reader, out DateTimeOffset? value)
    {
        value = null;
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return true;
            case JsonTokenType.String when reader.TryGetDateTimeOffset(out var parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }

    private struct RecentString
    {
        private byte[]? _utf8;
        private string? _value;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool TryRead(ref Utf8JsonReader reader, out string? value)
        {
            if (reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped && _utf8 is { } cached && reader.ValueSpan.SequenceEqual(cached))
            {
                value = _value;
                return true;
            }
            if (!TryString(ref reader, out value))
            {
                return false;
            }
            if (value is not null && !reader.ValueIsEscaped && reader.ValueSpan.Length <= 256)
            {
                _utf8 = reader.ValueSpan.ToArray();
                _value = value;
            }
            return true;
        }
    }
}
