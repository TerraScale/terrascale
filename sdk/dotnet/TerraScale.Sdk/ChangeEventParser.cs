using System.Text.Json;

namespace TerraScale.Sdk;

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
        return TryParse(data, out var wire)
            ? ServerSentEventReader.ToChangeEvent(sse, wire, fallbackId)
            : ServerSentEventReader.ToChangeEvent(sse, data, fallbackId);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool TryParse(ReadOnlySpan<byte> data, out ChangeEventWire? wire)
    {
        wire = null;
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
            string? eventType = null;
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
                    EventTypeField => _eventType.TryRead(ref reader, out eventType),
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
            wire = new ChangeEventWire(seq, hlc, opId, originNode, eventType, database, collection, documentId, document, timestamp, reason, lastEventId, documentOmitted);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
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
