using System.Text.Json;

namespace TerraScale.Sdk;

internal sealed class ChangeEventParser
{
    private const int SeqBit = 1 << 0;
    private const int HlcBit = 1 << 1;
    private const int OpIdBit = 1 << 2;
    private const int OriginNodeBit = 1 << 3;
    private const int EventTypeBit = 1 << 4;
    private const int DatabaseBit = 1 << 5;
    private const int CollectionBit = 1 << 6;
    private const int DocumentIdBit = 1 << 7;
    private const int DocumentBit = 1 << 8;
    private const int TimestampBit = 1 << 9;
    private const int ReasonBit = 1 << 10;
    private const int LastEventIdBit = 1 << 11;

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
                var bit = PropertyBit(reader.ValueSpan);
                if (!reader.Read() || (seen & bit) != 0)
                {
                    return false;
                }
                seen |= bit;
                var ok = bit switch
                {
                    0 => Skip(ref reader),
                    SeqBit => TryInt64(ref reader, out seq),
                    HlcBit => TryInt64(ref reader, out hlc),
                    OpIdBit => TryString(ref reader, out opId),
                    OriginNodeBit => _originNode.TryRead(ref reader, out originNode),
                    EventTypeBit => _eventType.TryRead(ref reader, out eventType),
                    DatabaseBit => _database.TryRead(ref reader, out database),
                    CollectionBit => _collection.TryRead(ref reader, out collection),
                    DocumentIdBit => TryString(ref reader, out documentId),
                    DocumentBit => TryDocument(ref reader, out document),
                    TimestampBit => TryTimestamp(ref reader, out timestamp),
                    ReasonBit => TryString(ref reader, out reason),
                    _ => TryString(ref reader, out lastEventId),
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
            wire = new ChangeEventWire(seq, hlc, opId, originNode, eventType, database, collection, documentId, document, timestamp, reason, lastEventId);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static int PropertyBit(ReadOnlySpan<byte> name) => name.Length switch
    {
        3 when name.SequenceEqual("seq"u8) => SeqBit,
        3 when name.SequenceEqual("hlc"u8) => HlcBit,
        4 when name.SequenceEqual("opId"u8) => OpIdBit,
        6 when name.SequenceEqual("reason"u8) => ReasonBit,
        8 when name.SequenceEqual("database"u8) => DatabaseBit,
        8 when name.SequenceEqual("document"u8) => DocumentBit,
        9 when name.SequenceEqual("eventType"u8) => EventTypeBit,
        9 when name.SequenceEqual("timestamp"u8) => TimestampBit,
        10 when name.SequenceEqual("originNode"u8) => OriginNodeBit,
        10 when name.SequenceEqual("collection"u8) => CollectionBit,
        10 when name.SequenceEqual("documentId"u8) => DocumentIdBit,
        11 when name.SequenceEqual("lastEventId"u8) => LastEventIdBit,
        _ => 0,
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
