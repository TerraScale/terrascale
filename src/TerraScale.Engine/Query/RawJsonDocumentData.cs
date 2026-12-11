using System.Buffers;
using System.Buffers.Text;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Query;

internal sealed class RawJsonDocumentData : IReadOnlyDictionary<string, JsonElement>
{
    public static readonly RawJsonDocumentData Empty = new("{}"u8.ToArray());

    private readonly byte[] _utf8Json;
    private readonly int _offset;
    private readonly int _length;
    private Dictionary<string, JsonElement>? _materialized;

    public RawJsonDocumentData(byte[] utf8Json) : this(utf8Json, 0, utf8Json.Length) { }

    public RawJsonDocumentData(byte[] utf8Json, int offset, int length)
    {
        _utf8Json = utf8Json;
        _offset = offset;
        _length = length;
    }

    public ReadOnlySpan<byte> Utf8Json => _utf8Json.AsSpan(_offset, _length);

    public int Count => Materialized().Count;

    public IEnumerable<string> Keys => Materialized().Keys;

    public IEnumerable<JsonElement> Values => Materialized().Values;

    public JsonElement this[string key] => Materialized()[key];

    public bool ContainsKey(string key) => Materialized().ContainsKey(key);

    public bool TryGetValue(string key, out JsonElement value) => Materialized().TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() => Materialized().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private Dictionary<string, JsonElement> Materialized()
    {
        if (Volatile.Read(ref _materialized) is { } existing) { return existing; }
        var parsed = ParseObject(_utf8Json.AsSpan(_offset, _length));
        return Interlocked.CompareExchange(ref _materialized, parsed, null) ?? parsed;
    }

    private static Dictionary<string, JsonElement> ParseObject(ReadOnlySpan<byte> utf8)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (utf8.Length <= 2) { return result; }
        var root = EngineJson.ParseStandalone(utf8);
        if (root.ValueKind != JsonValueKind.Object) { return result; }
        foreach (var prop in root.EnumerateObject()) { result[prop.Name] = EngineJson.NormalizeDetached(prop.Value); }
        return result;
    }
}

public sealed class StoredDocumentJsonConverter : JsonConverter<StoredDocument>
{
    internal static readonly SearchValues<char> SafeIdChars =
        SearchValues.Create(" !#$%()*,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~");

    private struct CachedDayPrefix
    {
        public int DayKey;
        public ulong Lo;
        public uint Hi;
    }

    [ThreadStatic]
    private static CachedDayPrefix _cachedDayPrefix;

    public override StoredDocument? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ReadDocument(ref reader);

    public override void Write(Utf8JsonWriter writer, StoredDocument value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        var camelCase = ReferenceEquals(options.PropertyNamingPolicy, JsonNamingPolicy.CamelCase);
        if (camelCase && !options.WriteIndented && CanWriteDocumentDirect(value))
        {
            var buf = EngineJson.AcquireBuffer();
            try
            {
                WriteDocumentDirect(buf, value);
                writer.WriteRawValue(buf.WrittenSpan, skipInputValidation: true);
            }
            finally { EngineJson.ReleaseBuffer(buf); }
            return;
        }
        WriteDocument(writer, value, camelCase, options);
    }

    public static bool TryWriteDirect(IBufferWriter<byte> destination, StoredDocument value)
    {
        if (!CanWriteDocumentDirect(value)) { return false; }
        WriteDocumentDirect(destination, value);
        return true;
    }

    public static void WriteData(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement> data) =>
        DocumentDataJsonConverter.WriteData(writer, data);

    internal static void WriteDocumentUtf8(IBufferWriter<byte> destination, StoredDocument doc)
    {
        if (TryWriteDirect(destination, doc)) { return; }
        if (destination is ArrayBufferWriter<byte> abw)
        {
            var fast = EngineJson.AcquireFastWriter(abw);
            try { WriteDocument(fast, doc, camelCase: true, EngineJson.Options); fast.Flush(); }
            finally { EngineJson.ReleaseFastWriter(fast); }
            return;
        }
        using var writer = new Utf8JsonWriter(destination, EngineJson.FastWriterOptions);
        WriteDocument(writer, doc, camelCase: true, EngineJson.Options);
        writer.Flush();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanWriteDocumentDirect(StoredDocument? doc) =>
        doc is { Id: not null, Data: RawJsonDocumentData }
        && doc.CreatedAt.Offset == TimeSpan.Zero
        && doc.UpdatedAt.Offset == TimeSpan.Zero
        && !doc.Id.AsSpan().ContainsAnyExcept(SafeIdChars);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EnsureSpan(IBufferWriter<byte> buf, ref Span<byte> dst, ref int pos, int needed)
    {
        if (dst.Length - pos < needed)
        {
            if (pos > 0) { buf.Advance(pos); pos = 0; }
            dst = buf.GetSpan(Math.Max(needed, 512));
        }
    }

    internal static void WriteDocumentDirect(IBufferWriter<byte> buf, StoredDocument doc)
    {
        var dst = buf.GetSpan(512);
        var pos = 0;
        WriteDocumentDirect(buf, ref dst, ref pos, doc);
        buf.Advance(pos);
    }

    internal static void WriteDocumentDirect(IBufferWriter<byte> buf, ref Span<byte> dst, ref int pos, StoredDocument doc)
    {
        var idChars = doc.Id.AsSpan();
        var rawJson = ((RawJsonDocumentData)doc.Data).Utf8Json;
        EnsureSpan(buf, ref dst, ref pos, 113 + idChars.Length + rawJson.Length);
        "{\"id\":\""u8.CopyTo(dst.Slice(pos));
        pos += 7;
        if (!idChars.IsEmpty)
        {
            Ascii.FromUtf16(idChars, dst.Slice(pos, idChars.Length), out _);
            pos += idChars.Length;
        }
        "\",\"createdAt\":"u8.CopyTo(dst.Slice(pos));
        pos += 14;
        var createdStart = pos;
        var createdLen = FormatUtcDateTimeOffsetQuoted(doc.CreatedAt, dst.Slice(pos));
        pos += createdLen;
        ",\"updatedAt\":"u8.CopyTo(dst.Slice(pos));
        pos += 13;
        if (doc.UpdatedAt.EqualsExact(doc.CreatedAt))
        {
            dst.Slice(createdStart, createdLen).CopyTo(dst.Slice(pos));
            pos += createdLen;
        }
        else
        {
            pos += FormatUtcDateTimeOffsetQuoted(doc.UpdatedAt, dst.Slice(pos));
        }
        ",\"data\":"u8.CopyTo(dst.Slice(pos));
        pos += 8;
        rawJson.CopyTo(dst.Slice(pos));
        pos += rawJson.Length;
        dst[pos++] = (byte)'}';
    }

    internal static string PropertyName(JsonSerializerOptions options, string pascalName) =>
        options.PropertyNamingPolicy?.ConvertName(pascalName) ?? pascalName;

    internal static bool IgnoreNull(JsonSerializerOptions options) =>
        options.DefaultIgnoreCondition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault;

    internal static string? ReadNullableString(ref Utf8JsonReader reader, string fieldName) => reader.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.String => reader.GetString(),
        _ => throw new JsonException($"Expected string or null for '{fieldName}'."),
    };

    internal static void WriteNullableString(Utf8JsonWriter writer, ReadOnlySpan<byte> name, string? value, bool ignoreNull)
    {
        if (value is not null) { writer.WriteString(name, value); }
        else if (!ignoreNull) { writer.WriteNull(name); }
    }

    internal static void WriteNullableString(Utf8JsonWriter writer, string name, string? value, bool ignoreNull)
    {
        if (value is not null) { writer.WriteString(name, value); }
        else if (!ignoreNull) { writer.WriteNull(name); }
    }

    internal static StoredDocument? ReadDocument(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) { return null; }
        if (reader.TokenType != JsonTokenType.StartObject) { throw new JsonException("Expected JSON object for StoredDocument."); }

        string? id = null;
        DateTimeOffset createdAt = default;
        DateTimeOffset updatedAt = default;
        IReadOnlyDictionary<string, JsonElement>? data = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) { return new StoredDocument(id!, createdAt, updatedAt, data!); }
            if (reader.TokenType != JsonTokenType.PropertyName) { throw new JsonException("Expected property name in StoredDocument."); }

            var name = reader.GetString();
            if (!reader.Read()) { throw new JsonException("Unexpected end of JSON in StoredDocument."); }

            if (string.Equals(name, "id", StringComparison.OrdinalIgnoreCase)) { id = ReadNullableString(ref reader, "id"); }
            else if (string.Equals(name, "createdAt", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TokenType != JsonTokenType.String) { throw new JsonException("Expected ISO-8601 date-time string for StoredDocument 'createdAt'."); }
                createdAt = reader.GetDateTimeOffset();
            }
            else if (string.Equals(name, "updatedAt", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TokenType != JsonTokenType.String) { throw new JsonException("Expected ISO-8601 date-time string for StoredDocument 'updatedAt'."); }
                updatedAt = reader.GetDateTimeOffset();
            }
            else if (string.Equals(name, "data", StringComparison.OrdinalIgnoreCase)) { data = DocumentDataJsonConverter.ReadData(ref reader); }
            else { reader.Skip(); }
        }

        throw new JsonException("Unexpected end of JSON in StoredDocument.");
    }

    internal static void WriteDocument(Utf8JsonWriter writer, StoredDocument? value, bool camelCase, JsonSerializerOptions options)
    {
        if (value is null) { writer.WriteNullValue(); return; }

        var ignoreNull = IgnoreNull(options);
        writer.WriteStartObject();
        if (camelCase)
        {
            WriteNullableString(writer, "id"u8, value.Id, ignoreNull);
            WriteTimestampsUtcFast(writer, value.CreatedAt, value.UpdatedAt);
            if (value.Data is not null) { writer.WritePropertyName("data"u8); DocumentDataJsonConverter.WriteData(writer, value.Data); }
            else if (!ignoreNull) { writer.WriteNull("data"u8); }
        }
        else
        {
            WriteNullableString(writer, PropertyName(options, "Id"), value.Id, ignoreNull);
            WriteTimestampsNamedUtcFast(writer, PropertyName(options, "CreatedAt"), PropertyName(options, "UpdatedAt"), value.CreatedAt, value.UpdatedAt);
            var dataProp = PropertyName(options, "Data");
            if (value.Data is not null) { writer.WritePropertyName(dataProp); DocumentDataJsonConverter.WriteData(writer, value.Data); }
            else if (!ignoreNull) { writer.WriteNull(dataProp); }
        }

        writer.WriteEndObject();
    }

    private static void WriteTimestampsUtcFast(Utf8JsonWriter writer, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        Span<byte> tsBuf = stackalloc byte[35];
        if (createdAt.Offset == TimeSpan.Zero)
        {
            var formatted = tsBuf[..FormatUtcDateTimeOffsetQuoted(createdAt, tsBuf)];
            writer.WritePropertyName("createdAt"u8);
            writer.WriteRawValue(formatted, skipInputValidation: true);
            if (updatedAt.EqualsExact(createdAt))
            {
                writer.WritePropertyName("updatedAt"u8);
                writer.WriteRawValue(formatted, skipInputValidation: true);
                return;
            }
        }
        else { writer.WriteString("createdAt"u8, createdAt); }

        if (updatedAt.Offset == TimeSpan.Zero)
        {
            writer.WritePropertyName("updatedAt"u8);
            writer.WriteRawValue(tsBuf[..FormatUtcDateTimeOffsetQuoted(updatedAt, tsBuf)], skipInputValidation: true);
        }
        else { writer.WriteString("updatedAt"u8, updatedAt); }
    }

    private static void WriteTimestampsNamedUtcFast(
        Utf8JsonWriter writer, string createdName, string updatedName, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        Span<byte> tsBuf = stackalloc byte[35];
        if (createdAt.Offset == TimeSpan.Zero)
        {
            var formatted = tsBuf[..FormatUtcDateTimeOffsetQuoted(createdAt, tsBuf)];
            writer.WritePropertyName(createdName);
            writer.WriteRawValue(formatted, skipInputValidation: true);
            if (updatedAt.EqualsExact(createdAt))
            {
                writer.WritePropertyName(updatedName);
                writer.WriteRawValue(formatted, skipInputValidation: true);
                return;
            }
        }
        else { writer.WriteString(createdName, createdAt); }

        if (updatedAt.Offset == TimeSpan.Zero)
        {
            writer.WritePropertyName(updatedName);
            writer.WriteRawValue(tsBuf[..FormatUtcDateTimeOffsetQuoted(updatedAt, tsBuf)], skipInputValidation: true);
        }
        else { writer.WriteString(updatedName, updatedAt); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteStoredTimestampUtf8(ReadOnlySpan<byte> storedUtf8, ref Span<byte> dst, ref int pos)
    {
        if (storedUtf8.Length == 28
            && storedUtf8[27] == (byte)'Z'
            && storedUtf8[19] == (byte)'.'
            && storedUtf8[10] == (byte)'T'
            && storedUtf8[4] == (byte)'-'
            && storedUtf8[7] == (byte)'-'
            && storedUtf8[13] == (byte)':'
            && storedUtf8[16] == (byte)':'
            && IsStoredTimestampDigits(storedUtf8))
        {
            var end = 27;
            while (end > 20 && storedUtf8[end - 1] == (byte)'0') { end--; }
            var copyLen = end == 20 ? 19 : end;
            dst[pos] = (byte)'"';
            storedUtf8.Slice(0, copyLen).CopyTo(dst.Slice(pos + 1));
            var tail = pos + 1 + copyLen;
            "+00:00\""u8.CopyTo(dst.Slice(tail));
            pos = tail + 7;
            return;
        }

        WriteStoredTimestampFallback(storedUtf8, dst, ref pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStoredTimestampDigits(ReadOnlySpan<byte> s) =>
        (uint)(s[0] - '0') <= 9 && (uint)(s[1] - '0') <= 9 && (uint)(s[2] - '0') <= 9 && (uint)(s[3] - '0') <= 9
        && (uint)(s[5] - '0') <= 9 && (uint)(s[6] - '0') <= 9 && (uint)(s[8] - '0') <= 9 && (uint)(s[9] - '0') <= 9
        && (uint)(s[11] - '0') <= 9 && (uint)(s[12] - '0') <= 9 && (uint)(s[14] - '0') <= 9 && (uint)(s[15] - '0') <= 9
        && (uint)(s[17] - '0') <= 9 && (uint)(s[18] - '0') <= 9
        && (uint)(s[20] - '0') <= 9 && (uint)(s[21] - '0') <= 9 && (uint)(s[22] - '0') <= 9 && (uint)(s[23] - '0') <= 9
        && (uint)(s[24] - '0') <= 9 && (uint)(s[25] - '0') <= 9 && (uint)(s[26] - '0') <= 9;

    private static void WriteStoredTimestampFallback(ReadOnlySpan<byte> storedUtf8, Span<byte> dst, ref int pos)
    {
        var dto = QueryCompiler.ParseTimestampUtf8(storedUtf8);
        if (dto.Offset == TimeSpan.Zero) { pos += FormatUtcDateTimeOffsetQuoted(dto, dst.Slice(pos)); return; }
        var tmp = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(tmp);
        try
        {
            writer.WriteStringValue(dto);
            writer.Flush();
            var written = tmp.WrittenSpan;
            written.CopyTo(dst.Slice(pos));
            pos += written.Length;
        }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(tmp); }
    }

    private static int FormatUtcDateTimeOffsetQuoted(DateTimeOffset value, Span<byte> dst)
    {
        var ticks = value.DateTime.Ticks;
        var dayNumber = (int)(ticks / TimeSpan.TicksPerDay);
        var dayKey = dayNumber + 1;
        var cached = _cachedDayPrefix;
        if (cached.DayKey == dayKey)
        {
            MemoryMarshal.Write(dst, in cached.Lo);
            MemoryMarshal.Write(dst.Slice(8), in cached.Hi);
        }
        else
        {
            var (year, month, day) = DateOnly.FromDayNumber(dayNumber);
            var yHi = year / 100;
            var yLo = year - yHi * 100;
            dst[0] = (byte)'"';
            dst[1] = (byte)('0' + yHi / 10); dst[2] = (byte)('0' + yHi % 10);
            dst[3] = (byte)('0' + yLo / 10); dst[4] = (byte)('0' + yLo % 10);
            dst[5] = (byte)'-'; dst[6] = (byte)('0' + month / 10); dst[7] = (byte)('0' + month % 10);
            dst[8] = (byte)'-'; dst[9] = (byte)('0' + day / 10); dst[10] = (byte)('0' + day % 10);
            dst[11] = (byte)'T';
            _cachedDayPrefix = new CachedDayPrefix { DayKey = dayKey, Lo = MemoryMarshal.Read<ulong>(dst), Hi = MemoryMarshal.Read<uint>(dst.Slice(8)) };
        }

        var timeTicks = ticks - (long)dayNumber * TimeSpan.TicksPerDay;
        var totalSeconds = timeTicks / TimeSpan.TicksPerSecond;
        var fraction = (int)(timeTicks - totalSeconds * TimeSpan.TicksPerSecond);
        var hour = (int)(totalSeconds / 3600);
        var rem = (int)(totalSeconds - hour * 3600);
        var minute = rem / 60;
        var second = rem - minute * 60;

        dst[12] = (byte)('0' + hour / 10); dst[13] = (byte)('0' + hour % 10); dst[14] = (byte)':';
        dst[15] = (byte)('0' + minute / 10); dst[16] = (byte)('0' + minute % 10); dst[17] = (byte)':';
        dst[18] = (byte)('0' + second / 10); dst[19] = (byte)('0' + second % 10);

        var pos = 20;
        if (fraction != 0)
        {
            dst[20] = (byte)'.';
            var f = fraction;
            for (var i = 27; i >= 21; i--) { var q = f / 10; dst[i] = (byte)('0' + (f - q * 10)); f = q; }
            pos = 28;
            while (dst[pos - 1] == (byte)'0') { pos--; }
        }

        dst[pos] = (byte)'+';
        dst[pos + 1] = (byte)'0'; dst[pos + 2] = (byte)'0'; dst[pos + 3] = (byte)':';
        dst[pos + 4] = (byte)'0'; dst[pos + 5] = (byte)'0'; dst[pos + 6] = (byte)'"';
        return pos + 7;
    }
}

public sealed class QueryResponseJsonConverter : JsonConverter<QueryResponse>
{
    public override QueryResponse? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (reader.TokenType == JsonTokenType.Null) { return null; }
        if (reader.TokenType != JsonTokenType.StartObject) { throw new JsonException("Expected JSON object for QueryResponse."); }

        List<StoredDocument>? items = null;
        long total = 0;
        int limit = 0;
        int offset = 0;
        string? nextCursor = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) { return new QueryResponse(items!, total, limit, offset, nextCursor); }
            if (reader.TokenType != JsonTokenType.PropertyName) { throw new JsonException("Expected property name in QueryResponse."); }
            var name = reader.GetString();
            if (!reader.Read()) { throw new JsonException("Unexpected end of JSON in QueryResponse."); }

            if (string.Equals(name, "items", StringComparison.OrdinalIgnoreCase)) { items = ReadItems(ref reader); }
            else if (string.Equals(name, "total", StringComparison.OrdinalIgnoreCase)) { total = ReadInt64(ref reader, options); }
            else if (string.Equals(name, "limit", StringComparison.OrdinalIgnoreCase)) { limit = ReadInt32(ref reader, options); }
            else if (string.Equals(name, "offset", StringComparison.OrdinalIgnoreCase)) { offset = ReadInt32(ref reader, options); }
            else if (string.Equals(name, "nextCursor", StringComparison.OrdinalIgnoreCase)) { nextCursor = StoredDocumentJsonConverter.ReadNullableString(ref reader, "nextCursor"); }
            else { reader.Skip(); }
        }

        throw new JsonException("Unexpected end of JSON in QueryResponse.");
    }

    public override void Write(Utf8JsonWriter writer, QueryResponse value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        var camelCase = ReferenceEquals(options.PropertyNamingPolicy, JsonNamingPolicy.CamelCase);
        var ignoreNull = StoredDocumentJsonConverter.IgnoreNull(options);
        if (camelCase && !options.WriteIndented && value.Items is not null && CanWriteDirect(value))
        {
            var buf = EngineJson.AcquireBuffer();
            try
            {
                WriteDirect(buf, value, ignoreNull);
                writer.WriteRawValue(buf.WrittenSpan, skipInputValidation: true);
            }
            finally { EngineJson.ReleaseBuffer(buf); }
            return;
        }
        WriteFallback(writer, value, camelCase, ignoreNull, options);
    }

    public static bool TryWriteDirect(IBufferWriter<byte> destination, QueryResponse value, bool ignoreNull = true)
    {
        if (value is not { Items: not null } || !CanWriteDirect(value)) { return false; }
        WriteDirect(destination, value, ignoreNull);
        return true;
    }

    internal static void WriteQueryResponseUtf8(IBufferWriter<byte> destination, QueryResponse value)
    {
        if (TryWriteDirect(destination, value, ignoreNull: true)) { return; }
        if (destination is ArrayBufferWriter<byte> abw)
        {
            var fast = EngineJson.AcquireFastWriter(abw);
            try { WriteFallback(fast, value, camelCase: true, ignoreNull: true, EngineJson.Options); fast.Flush(); }
            finally { EngineJson.ReleaseFastWriter(fast); }
            return;
        }
        using var writer = new Utf8JsonWriter(destination, EngineJson.FastWriterOptions);
        WriteFallback(writer, value, camelCase: true, ignoreNull: true, EngineJson.Options);
        writer.Flush();
    }

    private static void WriteFallback(Utf8JsonWriter writer, QueryResponse value, bool camelCase, bool ignoreNull, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Items is not null)
        {
            if (camelCase) { writer.WriteStartArray("items"u8); }
            else { writer.WriteStartArray(StoredDocumentJsonConverter.PropertyName(options, "Items")); }

            for (var i = 0; i < value.Items.Count; i++) { StoredDocumentJsonConverter.WriteDocument(writer, value.Items[i], camelCase, options); }
            writer.WriteEndArray();
        }
        else if (!ignoreNull)
        {
            if (camelCase) { writer.WriteNull("items"u8); }
            else { writer.WriteNull(StoredDocumentJsonConverter.PropertyName(options, "Items")); }
        }

        if (camelCase)
        {
            writer.WriteNumber("total"u8, value.Total);
            writer.WriteNumber("limit"u8, value.Limit);
            writer.WriteNumber("offset"u8, value.Offset);
            StoredDocumentJsonConverter.WriteNullableString(writer, "nextCursor"u8, value.NextCursor, ignoreNull);
        }
        else
        {
            writer.WriteNumber(StoredDocumentJsonConverter.PropertyName(options, "Total"), value.Total);
            writer.WriteNumber(StoredDocumentJsonConverter.PropertyName(options, "Limit"), value.Limit);
            writer.WriteNumber(StoredDocumentJsonConverter.PropertyName(options, "Offset"), value.Offset);
            StoredDocumentJsonConverter.WriteNullableString(writer, StoredDocumentJsonConverter.PropertyName(options, "NextCursor"), value.NextCursor, ignoreNull);
        }

        writer.WriteEndObject();
    }

    private static bool CanWriteDirect(QueryResponse value)
    {
        if (value.NextCursor is { } cursor && cursor.AsSpan().ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars)) { return false; }

        var items = value.Items;
        for (var i = 0; i < items.Count; i++)
        {
            if (!StoredDocumentJsonConverter.CanWriteDocumentDirect(items[i])) { return false; }
        }
        return true;
    }

    private static void WriteDirect(IBufferWriter<byte> buf, QueryResponse value, bool ignoreNull)
    {
        var items = value.Items;
        var dst = buf.GetSpan(items.Count > 0 ? Math.Min(Math.Max(items.Count * 256, 512), 32768) : 128);
        "{\"items\":["u8.CopyTo(dst);
        var pos = 10;
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                StoredDocumentJsonConverter.EnsureSpan(buf, ref dst, ref pos, 1);
                dst[pos++] = (byte)',';
            }
            StoredDocumentJsonConverter.WriteDocumentDirect(buf, ref dst, ref pos, items[i]);
        }

        var cursor = value.NextCursor;
        var cursorExtra = cursor is not null ? 16 + cursor.Length : (ignoreNull ? 0 : 18);
        StoredDocumentJsonConverter.EnsureSpan(buf, ref dst, ref pos, 72 + cursorExtra);
        "],\"total\":"u8.CopyTo(dst.Slice(pos));
        pos += 10;
        if (!Utf8Formatter.TryFormat(value.Total, dst.Slice(pos), out var n)) { throw new UnreachableException(); }
        pos += n;
        ",\"limit\":"u8.CopyTo(dst.Slice(pos));
        pos += 9;
        if (!Utf8Formatter.TryFormat(value.Limit, dst.Slice(pos), out n)) { throw new UnreachableException(); }
        pos += n;
        ",\"offset\":"u8.CopyTo(dst.Slice(pos));
        pos += 10;
        if (!Utf8Formatter.TryFormat(value.Offset, dst.Slice(pos), out n)) { throw new UnreachableException(); }
        pos += n;
        if (cursor is not null)
        {
            ",\"nextCursor\":\""u8.CopyTo(dst.Slice(pos));
            pos += 15;
            if (cursor.Length > 0)
            {
                Ascii.FromUtf16(cursor.AsSpan(), dst.Slice(pos, cursor.Length), out _);
                pos += cursor.Length;
            }
            dst[pos++] = (byte)'"';
        }
        else if (!ignoreNull)
        {
            ",\"nextCursor\":null"u8.CopyTo(dst.Slice(pos));
            pos += 18;
        }

        dst[pos++] = (byte)'}';
        buf.Advance(pos);
    }

    internal static string EncodeCursorFast(byte[] cursorPrefixUtf8, object?[] values)
    {
        var buffer = EngineJson.AcquireBuffer();
        try { WriteCursorJson(buffer, cursorPrefixUtf8, values); return Base64Url.EncodeToString(buffer.WrittenSpan); }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    internal static void WriteNextCursorDirect(
        IBufferWriter<byte> destination, ref Span<byte> dst, ref int pos, byte[] cursorPrefixUtf8, object?[] values)
    {
        var buffer = EngineJson.AcquireBuffer();
        try
        {
            WriteCursorJson(buffer, cursorPrefixUtf8, values);
            var rawCursor = buffer.WrittenSpan;
            var encodedLen = Base64Url.GetEncodedLength(rawCursor.Length);
            var lit = ",\"nextCursor\":\""u8;
            StoredDocumentJsonConverter.EnsureSpan(destination, ref dst, ref pos, lit.Length + encodedLen + 1);
            lit.CopyTo(dst.Slice(pos));
            pos += lit.Length;
            pos += Base64Url.EncodeToUtf8(rawCursor, dst.Slice(pos, encodedLen));
            dst[pos++] = (byte)'"';
        }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    private static void WriteCursorJson(ArrayBufferWriter<byte> buffer, byte[] cursorPrefixUtf8, object?[] values)
    {
        cursorPrefixUtf8.CopyTo(buffer.GetSpan(cursorPrefixUtf8.Length));
        buffer.Advance(cursorPrefixUtf8.Length);
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0) { buffer.GetSpan(1)[0] = (byte)','; buffer.Advance(1); }
            var value = values[i];
            if (value is null) { "null"u8.CopyTo(buffer.GetSpan(4)); buffer.Advance(4); }
            else if (value is long l)
            {
                if (!Utf8Formatter.TryFormat(l, buffer.GetSpan(21), out var written)) { throw new UnreachableException(); }
                buffer.Advance(written);
            }
            else if (value is string s)
            {
                var chars = s.AsSpan();
                if (!chars.ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars))
                {
                    var needed = chars.Length + 2;
                    var span = buffer.GetSpan(needed);
                    span[0] = (byte)'"';
                    Ascii.FromUtf16(chars, span.Slice(1, chars.Length), out _);
                    span[chars.Length + 1] = (byte)'"';
                    buffer.Advance(needed);
                }
                else
                {
                    var w = EngineJson.AcquireFastWriter(buffer);
                    try { w.WriteStringValue(s); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); }
                }
            }
            else if (value is double d && double.IsFinite(d) && Utf8Formatter.TryFormat(d, buffer.GetSpan(32), out var dWritten))
            {
                buffer.Advance(dWritten);
            }
            else if (value is double d2)
            {
                var w = EngineJson.AcquireFastWriter(buffer);
                try { w.WriteNumberValue(d2); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); }
            }
            else
            {
                var str = value is byte[] bytes ? Convert.ToBase64String(bytes) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                var w = EngineJson.AcquireFastWriter(buffer);
                try { w.WriteStringValue(str); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); }
            }
        }
        "]}"u8.CopyTo(buffer.GetSpan(2));
        buffer.Advance(2);
    }

    private static List<StoredDocument>? ReadItems(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) { return null; }
        if (reader.TokenType != JsonTokenType.StartArray) { throw new JsonException("Expected JSON array for QueryResponse 'items'."); }

        var items = new List<StoredDocument>();
        while (true)
        {
            if (!reader.Read()) { throw new JsonException("Unexpected end of JSON in QueryResponse 'items'."); }
            if (reader.TokenType == JsonTokenType.EndArray) { return items; }
            items.Add(StoredDocumentJsonConverter.ReadDocument(ref reader)!);
        }
    }

    private static long ReadInt64(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number) { return reader.GetInt64(); }
        if (reader.TokenType == JsonTokenType.String
            && options.NumberHandling.HasFlag(JsonNumberHandling.AllowReadingFromString)
            && long.TryParse(reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) { return parsed; }
        throw new JsonException("Expected Int64 value.");
    }

    private static int ReadInt32(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number) { return reader.GetInt32(); }
        if (reader.TokenType == JsonTokenType.String
            && options.NumberHandling.HasFlag(JsonNumberHandling.AllowReadingFromString)
            && int.TryParse(reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) { return parsed; }
        throw new JsonException("Expected Int32 value.");
    }
}

public sealed class AggregateRowsJsonConverter : JsonConverter<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>
{
    public override IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ReadRows(ref reader);

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        WriteRows(writer, value);
    }

    internal static IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? ReadRows(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) { return null; }
        if (reader.TokenType != JsonTokenType.StartArray) { throw new JsonException("Expected JSON array for AggregateResponse 'rows'."); }
        var rows = new List<IReadOnlyDictionary<string, JsonElement>>();
        while (true)
        {
            if (!reader.Read()) { throw new JsonException("Unexpected end of JSON in AggregateResponse 'rows'."); }
            if (reader.TokenType == JsonTokenType.EndArray) { return rows; }
            rows.Add(DocumentDataJsonConverter.ReadData(ref reader)!);
        }
    }

    internal static void WriteRows(Utf8JsonWriter writer, IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> value)
    {
        writer.WriteStartArray();
        for (var i = 0; i < value.Count; i++)
        {
            var row = value[i];
            if (row is null) { writer.WriteNullValue(); }
            else if (row is RawJsonDocumentData raw) { writer.WriteRawValue(raw.Utf8Json, skipInputValidation: true); }
            else
            {
                writer.WriteStartObject();
                foreach (var field in row) { writer.WritePropertyName(field.Key); field.Value.WriteTo(writer); }
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
    }
}
