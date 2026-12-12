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
using SQLitePCL;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using SortKey = TerraScale.Engine.Storage.SortKey;

namespace TerraScale.Engine.Query;

internal sealed class RawJsonDocumentData(ReadOnlyMemory<byte> json, IReadOnlyList<FieldDefinition>? fields = null)
    : IReadOnlyDictionary<string, JsonElement>
{
    public static readonly RawJsonDocumentData Empty = new("{}"u8.ToArray());

    private Dictionary<string, JsonElement>? _materialized;

    public RawJsonDocumentData(byte[] utf8Json, int offset, int length) : this(utf8Json.AsMemory(offset, length)) { }

    public ReadOnlySpan<byte> Utf8Json => json.Span;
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
        var parsed = ParseObject();
        return Interlocked.CompareExchange(ref _materialized, parsed, null) ?? parsed;
    }

    private Dictionary<string, JsonElement> ParseObject()
    {
        if (json.Length <= 2) { return new(StringComparer.Ordinal); }
        var root = JsonElement.Parse(json.Span);
        if (root.ValueKind != JsonValueKind.Object) { return new(StringComparer.Ordinal); }
        var result = new Dictionary<string, JsonElement>(root.GetPropertyCount(), StringComparer.Ordinal);
        var index = 0;
        foreach (var prop in root.EnumerateObject())
        {
            var knownName = fields is not null && index < fields.Count ? fields[index].Name : null;
            var name = knownName is not null && prop.NameEquals(knownName) ? knownName : prop.Name;
            result[name] = EngineJson.NormalizeDetached(prop.Value);
            index++;
        }
        return result;
    }
}

public sealed class StoredDocumentJsonConverter : JsonConverter<StoredDocument>
{
    internal static readonly SearchValues<char> SafeIdChars =
        SearchValues.Create(" !#$%()*,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~");

    internal static readonly SearchValues<byte> SafeJsonStringBytes =
        SearchValues.Create(" !#$%()*,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~"u8);

    private struct CachedDayPrefix { public int DayKey; public ulong Lo; public uint Hi; }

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
            try { WriteDocumentDirect(buf, value); writer.WriteRawValue(buf.WrittenSpan, skipInputValidation: true); }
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
        DateTimeOffset cachedTs = default;
        var cachedTsLen = 0;
        WriteDocumentDirect(buf, ref dst, ref pos, doc, ref cachedTs, default, ref cachedTsLen);
    }

    internal static void WriteDocumentDirect(
        IBufferWriter<byte> buf, ref Span<byte> dst, ref int pos, StoredDocument doc,
        ref DateTimeOffset cachedTs, scoped Span<byte> cachedTsBuf, ref int cachedTsLen)
    {
        var idChars = doc.Id.AsSpan();
        var rawJson = ((RawJsonDocumentData)doc.Data).Utf8Json;
        EnsureSpan(buf, ref dst, ref pos, 113 + idChars.Length + rawJson.Length);
        "{\"id\":\""u8.CopyTo(dst.Slice(pos));
        pos += 7;
        if (!idChars.IsEmpty) { Ascii.FromUtf16(idChars, dst.Slice(pos, idChars.Length), out _); pos += idChars.Length; }
        "\",\"createdAt\":"u8.CopyTo(dst.Slice(pos));
        pos += 14;
        var createdStart = pos;
        var createdLen = WriteCachedUtcTimestampQuoted(doc.CreatedAt, dst.Slice(pos), ref cachedTs, cachedTsBuf, ref cachedTsLen);
        pos += createdLen;
        ",\"updatedAt\":"u8.CopyTo(dst.Slice(pos));
        pos += 13;
        if (doc.UpdatedAt.EqualsExact(doc.CreatedAt)) { dst.Slice(createdStart, createdLen).CopyTo(dst.Slice(pos)); pos += createdLen; }
        else { pos += WriteCachedUtcTimestampQuoted(doc.UpdatedAt, dst.Slice(pos), ref cachedTs, cachedTsBuf, ref cachedTsLen); }
        ",\"data\":"u8.CopyTo(dst.Slice(pos));
        pos += 8;
        rawJson.CopyTo(dst.Slice(pos));
        pos += rawJson.Length;
        dst[pos++] = (byte)'}';
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteCachedUtcTimestampQuoted(
        DateTimeOffset value, Span<byte> dst, ref DateTimeOffset cachedTs, scoped Span<byte> cachedTsBuf, ref int cachedTsLen)
    {
        if (cachedTsLen > 0 && value.EqualsExact(cachedTs)) { cachedTsBuf.Slice(0, cachedTsLen).CopyTo(dst); return cachedTsLen; }
        var len = FormatUtcDateTimeOffsetQuoted(value, dst);
        if (!cachedTsBuf.IsEmpty) { dst.Slice(0, len).CopyTo(cachedTsBuf); cachedTs = value; cachedTsLen = len; }
        return len;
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
            WriteTimestampsUtcFast(writer, "createdAt"u8, "updatedAt"u8, value.CreatedAt, value.UpdatedAt);
            if (value.Data is not null) { writer.WritePropertyName("data"u8); DocumentDataJsonConverter.WriteData(writer, value.Data); }
            else if (!ignoreNull) { writer.WriteNull("data"u8); }
        }
        else
        {
            WriteNullableString(writer, PropertyName(options, "Id"), value.Id, ignoreNull);
            if (options.PropertyNamingPolicy is null) { WriteTimestampsUtcFast(writer, "CreatedAt"u8, "UpdatedAt"u8, value.CreatedAt, value.UpdatedAt); }
            else { WriteTimestampsUtcFast(writer, Encoding.UTF8.GetBytes(PropertyName(options, "CreatedAt")), Encoding.UTF8.GetBytes(PropertyName(options, "UpdatedAt")), value.CreatedAt, value.UpdatedAt); }
            var dataProp = PropertyName(options, "Data");
            if (value.Data is not null) { writer.WritePropertyName(dataProp); DocumentDataJsonConverter.WriteData(writer, value.Data); }
            else if (!ignoreNull) { writer.WriteNull(dataProp); }
        }

        writer.WriteEndObject();
    }

    private static void WriteTimestampsUtcFast(
        Utf8JsonWriter writer, ReadOnlySpan<byte> createdName, ReadOnlySpan<byte> updatedName, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        Span<byte> tsBuf = stackalloc byte[35];
        if (createdAt.Offset == TimeSpan.Zero)
        {
            var formatted = tsBuf[..FormatUtcDateTimeOffsetQuoted(createdAt, tsBuf)];
            writer.WritePropertyName(createdName);
            writer.WriteRawValue(formatted, skipInputValidation: true);
            if (updatedAt.EqualsExact(createdAt)) { writer.WritePropertyName(updatedName); writer.WriteRawValue(formatted, skipInputValidation: true); return; }
        }
        else { writer.WriteString(createdName, createdAt); }

        if (updatedAt.Offset == TimeSpan.Zero) { writer.WritePropertyName(updatedName); writer.WriteRawValue(tsBuf[..FormatUtcDateTimeOffsetQuoted(updatedAt, tsBuf)], skipInputValidation: true); }
        else { writer.WriteString(updatedName, updatedAt); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteStoredTimestampUtf8(ReadOnlySpan<byte> storedUtf8, ref Span<byte> dst, ref int pos)
    {
        if (storedUtf8.Length == 28 && IsValidStoredTimestamp(storedUtf8))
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
    private static bool IsValidStoredTimestamp(ReadOnlySpan<byte> s)
    {
        if (!BitConverter.IsLittleEndian) { return IsValidStoredTimestampScalar(s); }
        var w0 = MemoryMarshal.Read<ulong>(s);
        var w1 = MemoryMarshal.Read<ulong>(s.Slice(8));
        var w2 = MemoryMarshal.Read<ulong>(s.Slice(16));
        var w3 = MemoryMarshal.Read<ulong>(s.Slice(20));
        return (((w0 & 0xFF00_00FF_0000_0000UL) ^ 0x2D00_002D_0000_0000UL)
            | ((w1 & 0x0000_FF00_00FF_0000UL) ^ 0x0000_3A00_0054_0000UL)
            | ((w2 & 0x0000_0000_FF00_00FFUL) ^ 0x0000_0000_2E00_003AUL)
            | ((w3 & 0xFF00_0000_0000_0000UL) ^ 0x5A00_0000_0000_0000UL)
            | NonDigits(w0, 0x00FF_FF00_FFFF_FFFFUL)
            | NonDigits(w1, 0xFFFF_00FF_FF00_FFFFUL)
            | NonDigits(w2, 0x0000_0000_00FF_FF00UL)
            | NonDigits(w3, 0x00FF_FFFF_FFFF_FFFFUL)) == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NonDigits(ulong w, ulong laneMask)
    {
        var u = (w ^ 0x3030_3030_3030_3030UL) & laneMask;
        return (u | ((u & 0x0F0F_0F0F_0F0F_0F0FUL) + 0x0606_0606_0606_0606UL)) & 0xF0F0_F0F0_F0F0_F0F0UL;
    }

    private static bool IsValidStoredTimestampScalar(ReadOnlySpan<byte> s)
    {
        if (s[4] != (byte)'-' || s[7] != (byte)'-' || s[10] != (byte)'T' || s[13] != (byte)':' || s[16] != (byte)':' || s[19] != (byte)'.' || s[27] != (byte)'Z') { return false; }
        var bad = 0;
        for (var i = 0; i < 27; i++) { if (i is 4 or 7 or 10 or 13 or 16 or 19) { continue; } bad |= (uint)(s[i] - '0') <= 9 ? 0 : 1; }
        return bad == 0;
    }

    private static void WriteStoredTimestampFallback(ReadOnlySpan<byte> storedUtf8, Span<byte> dst, ref int pos)
    {
        var dto = QueryCompiler.ParseTimestampUtf8(storedUtf8);
        if (dto.Offset == TimeSpan.Zero) { pos += FormatUtcDateTimeOffsetQuoted(dto, dst.Slice(pos)); return; }
        var tmp = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(tmp);
        try { writer.WriteStringValue(dto); writer.Flush(); var written = tmp.WrittenSpan; written.CopyTo(dst.Slice(pos)); pos += written.Length; }
        finally { EngineJson.ReleaseFastWriter(writer); EngineJson.ReleaseBuffer(tmp); }
    }

    internal static int WriteUtcTimestampIsoZ(DateTimeOffset utcNow, Span<byte> dest)
    {
        var ticks = utcNow.UtcDateTime.Ticks;
        var dayNumber = (int)(ticks / TimeSpan.TicksPerDay);
        WriteDayPrefix(dayNumber, dest);
        WriteTimeOfDay(ticks - (long)dayNumber * TimeSpan.TicksPerDay, dest.Slice(11), out var fraction);
        dest[19] = (byte)'.';
        var f = fraction;
        for (var i = 26; i >= 20; i--) { var q = f / 10; dest[i] = (byte)('0' + (f - q * 10)); f = q; }
        dest[27] = (byte)'Z';
        return 28;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteDayPrefix(int dayNumber, Span<byte> dst)
    {
        var dayKey = dayNumber + 1;
        var cached = _cachedDayPrefix;
        if (cached.DayKey == dayKey) { MemoryMarshal.Write(dst, in cached.Lo); MemoryMarshal.Write(dst.Slice(7), in cached.Hi); return; }
        var (year, month, day) = DateOnly.FromDayNumber(dayNumber);
        var yHi = year / 100;
        var yLo = year - yHi * 100;
        dst[0] = (byte)('0' + yHi / 10); dst[1] = (byte)('0' + yHi % 10);
        dst[2] = (byte)('0' + yLo / 10); dst[3] = (byte)('0' + yLo % 10);
        dst[4] = (byte)'-'; dst[5] = (byte)('0' + month / 10); dst[6] = (byte)('0' + month % 10);
        dst[7] = (byte)'-'; dst[8] = (byte)('0' + day / 10); dst[9] = (byte)('0' + day % 10);
        dst[10] = (byte)'T';
        _cachedDayPrefix = new CachedDayPrefix { DayKey = dayKey, Lo = MemoryMarshal.Read<ulong>(dst), Hi = MemoryMarshal.Read<uint>(dst.Slice(7)) };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteTimeOfDay(long timeTicks, Span<byte> dst, out int fraction)
    {
        var totalSeconds = timeTicks / TimeSpan.TicksPerSecond;
        fraction = (int)(timeTicks - totalSeconds * TimeSpan.TicksPerSecond);
        var hour = (int)(totalSeconds / 3600);
        var rem = (int)(totalSeconds - hour * 3600);
        var minute = rem / 60;
        var second = rem - minute * 60;
        dst[0] = (byte)('0' + hour / 10); dst[1] = (byte)('0' + hour % 10); dst[2] = (byte)':';
        dst[3] = (byte)('0' + minute / 10); dst[4] = (byte)('0' + minute % 10); dst[5] = (byte)':';
        dst[6] = (byte)('0' + second / 10); dst[7] = (byte)('0' + second % 10);
    }

    private static int FormatUtcDateTimeOffsetQuoted(DateTimeOffset value, Span<byte> dst)
    {
        var ticks = value.DateTime.Ticks;
        var dayNumber = (int)(ticks / TimeSpan.TicksPerDay);
        dst[0] = (byte)'"';
        WriteDayPrefix(dayNumber, dst.Slice(1));
        WriteTimeOfDay(ticks - (long)dayNumber * TimeSpan.TicksPerDay, dst.Slice(12), out var fraction);
        var pos = 20;
        if (fraction != 0)
        {
            dst[20] = (byte)'.';
            var f = fraction;
            for (var i = 27; i >= 21; i--) { var q = f / 10; dst[i] = (byte)('0' + (f - q * 10)); f = q; }
            pos = 28;
            while (dst[pos - 1] == (byte)'0') { pos--; }
        }
        "+00:00\""u8.CopyTo(dst.Slice(pos));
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
            try { WriteDirect(buf, value, ignoreNull); writer.WriteRawValue(buf.WrittenSpan, skipInputValidation: true); }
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
            if (camelCase) { writer.WriteStartArray("items"u8); } else { writer.WriteStartArray(StoredDocumentJsonConverter.PropertyName(options, "Items")); }
            for (var i = 0; i < value.Items.Count; i++) { StoredDocumentJsonConverter.WriteDocument(writer, value.Items[i], camelCase, options); }
            writer.WriteEndArray();
        }
        else if (!ignoreNull)
        {
            if (camelCase) { writer.WriteNull("items"u8); } else { writer.WriteNull(StoredDocumentJsonConverter.PropertyName(options, "Items")); }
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
        for (var i = 0; i < items.Count; i++) { if (!StoredDocumentJsonConverter.CanWriteDocumentDirect(items[i])) { return false; } }
        return true;
    }

    private static void WriteDirect(IBufferWriter<byte> buf, QueryResponse value, bool ignoreNull)
    {
        var items = value.Items;
        var dst = buf.GetSpan(items.Count > 0 ? Math.Min(Math.Max(items.Count * 256, 512), 32768) : 128);
        "{\"items\":["u8.CopyTo(dst);
        var pos = 10;
        Span<byte> cachedTsBuf = stackalloc byte[35];
        DateTimeOffset cachedTs = default;
        var cachedTsLen = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) { StoredDocumentJsonConverter.EnsureSpan(buf, ref dst, ref pos, 1); dst[pos++] = (byte)','; }
            StoredDocumentJsonConverter.WriteDocumentDirect(buf, ref dst, ref pos, items[i], ref cachedTs, cachedTsBuf, ref cachedTsLen);
        }

        var cursor = value.NextCursor;
        var cursorExtra = cursor is not null ? 16 + cursor.Length : (ignoreNull ? 0 : 18);
        WritePageMetadata(buf, ref dst, ref pos, value.Total, value.Limit, value.Offset, cursorExtra);
        if (cursor is not null)
        {
            ",\"nextCursor\":\""u8.CopyTo(dst.Slice(pos));
            pos += 15;
            if (cursor.Length > 0) { Ascii.FromUtf16(cursor.AsSpan(), dst.Slice(pos, cursor.Length), out _); pos += cursor.Length; }
            dst[pos++] = (byte)'"';
        }
        else if (!ignoreNull) { ",\"nextCursor\":null"u8.CopyTo(dst.Slice(pos)); pos += 18; }

        dst[pos++] = (byte)'}';
        buf.Advance(pos);
    }

    internal static void WritePageMetadata(IBufferWriter<byte> buf, ref Span<byte> dst, ref int pos, long total, int limit, int offset, int cursorExtra = 0)
    {
        StoredDocumentJsonConverter.EnsureSpan(buf, ref dst, ref pos, 72 + cursorExtra);
        "],\"total\":"u8.CopyTo(dst.Slice(pos));
        pos += 10;
        if (!Utf8Formatter.TryFormat(total, dst.Slice(pos), out var n)) { throw new UnreachableException(); }
        pos += n;
        ",\"limit\":"u8.CopyTo(dst.Slice(pos));
        pos += 9;
        if (!Utf8Formatter.TryFormat(limit, dst.Slice(pos), out n)) { throw new UnreachableException(); }
        pos += n;
        ",\"offset\":"u8.CopyTo(dst.Slice(pos));
        pos += 10;
        if (!Utf8Formatter.TryFormat(offset, dst.Slice(pos), out n)) { throw new UnreachableException(); }
        pos += n;
    }

    internal static void EncodeCursorDirectFromStmt(
        IReadOnlyList<SortKey> keys, nint pStmt, int keyOrdinal, IBufferWriter<byte> destination,
        int[]? keyColumnOrdinals = null, byte[]? cursorPrefixUtf8 = null)
    {
        Span<byte> stackBuf = stackalloc byte[256];
        if (TryWriteCursorJsonFromStmtToStack(keys, pStmt, keyOrdinal, keyColumnOrdinals, cursorPrefixUtf8, stackBuf, out var len))
        {
            WriteEncodedCursorField(destination, stackBuf.Slice(0, len));
            return;
        }
        var buffer = EngineJson.AcquireBuffer();
        try { WriteCursorJsonFromStmtToBuffer(buffer, keys, pStmt, keyOrdinal, keyColumnOrdinals); WriteEncodedCursorField(destination, buffer.WrittenSpan); }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    internal static string EncodeCursorStringFromStmt(
        IReadOnlyList<SortKey> keys, nint pStmt, int keyOrdinal, int[]? keyColumnOrdinals = null, byte[]? cursorPrefixUtf8 = null)
    {
        Span<byte> stackBuf = stackalloc byte[256];
        if (TryWriteCursorJsonFromStmtToStack(keys, pStmt, keyOrdinal, keyColumnOrdinals, cursorPrefixUtf8, stackBuf, out var len))
        {
            return Base64Url.EncodeToString(stackBuf.Slice(0, len));
        }
        var buffer = EngineJson.AcquireBuffer();
        try { WriteCursorJsonFromStmtToBuffer(buffer, keys, pStmt, keyOrdinal, keyColumnOrdinals); return Base64Url.EncodeToString(buffer.WrittenSpan); }
        finally { EngineJson.ReleaseBuffer(buffer); }
    }

    private static void WriteEncodedCursorField(IBufferWriter<byte> destination, ReadOnlySpan<byte> rawCursor)
    {
        var encodedLen = Base64Url.GetEncodedLength(rawCursor.Length);
        var lit = ",\"nextCursor\":\""u8;
        var dst = destination.GetSpan(lit.Length + encodedLen + 1);
        lit.CopyTo(dst);
        var written = Base64Url.EncodeToUtf8(rawCursor, dst.Slice(lit.Length, encodedLen));
        dst[lit.Length + written] = (byte)'"';
        destination.Advance(lit.Length + written + 1);
    }

    private static bool TryWriteCursorJsonFromStmtToStack(
        IReadOnlyList<SortKey> keys, nint pStmt, int keyOrdinal, int[]? keyColumnOrdinals, byte[]? cursorPrefixUtf8, Span<byte> buf, out int written)
    {
        written = 0;
        var pos = 0;
        if (cursorPrefixUtf8 is not null)
        {
            if (buf.Length < cursorPrefixUtf8.Length) { return false; }
            cursorPrefixUtf8.CopyTo(buf);
            pos = cursorPrefixUtf8.Length;
        }
        else
        {
            if (buf.Length < 15) { return false; }
            "{\"s\":\""u8.CopyTo(buf);
            pos = 6;
            for (var i = 0; i < keys.Count; i++)
            {
                var field = keys[i].Field.AsSpan();
                if (field.ContainsAnyExcept(StoredDocumentJsonConverter.SafeIdChars) || buf.Length - pos < field.Length + 3) { return false; }
                if (!field.IsEmpty) { Ascii.FromUtf16(field, buf.Slice(pos, field.Length), out _); pos += field.Length; }
                buf[pos++] = (byte)':';
                buf[pos++] = keys[i].Descending ? (byte)'d' : (byte)'a';
                buf[pos++] = (byte)';';
            }
            if (buf.Length - pos < 7) { return false; }
            "\",\"v\":["u8.CopyTo(buf.Slice(pos));
            pos += 7;
        }

        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0) { if (buf.Length - pos < 1) { return false; } buf[pos++] = (byte)','; }
            var col = keyColumnOrdinals is not null ? keyColumnOrdinals[i] : keyOrdinal + i;
            switch (NativeSqlite.ColumnType(pStmt, col))
            {
                case raw.SQLITE_INTEGER:
                    if (buf.Length - pos < 21 || !Utf8Formatter.TryFormat(NativeSqlite.ColumnInt64(pStmt, col), buf.Slice(pos), out var n)) { return false; }
                    pos += n; break;
                case raw.SQLITE_FLOAT:
                    var d = NativeSqlite.ColumnDouble(pStmt, col);
                    if (!double.IsFinite(d) || buf.Length - pos < 32 || !Utf8Formatter.TryFormat(d, buf.Slice(pos), out n)) { return false; }
                    pos += n; break;
                case raw.SQLITE_TEXT:
                    var span = NativeSqlite.ColumnTextSpan(pStmt, col);
                    if (span.ContainsAnyExcept(StoredDocumentJsonConverter.SafeJsonStringBytes) || buf.Length - pos < span.Length + 2) { return false; }
                    buf[pos++] = (byte)'"'; span.CopyTo(buf.Slice(pos)); pos += span.Length; buf[pos++] = (byte)'"'; break;
                case raw.SQLITE_BLOB: return false;
                default:
                    if (buf.Length - pos < 4) { return false; }
                    "null"u8.CopyTo(buf.Slice(pos)); pos += 4; break;
            }
        }

        if (buf.Length - pos < 2) { return false; }
        buf[pos++] = (byte)']'; buf[pos++] = (byte)'}';
        written = pos;
        return true;
    }

    private static void WriteCursorJsonFromStmtToBuffer(
        ArrayBufferWriter<byte> buffer, IReadOnlyList<SortKey> keys, nint pStmt, int keyOrdinal, int[]? keyColumnOrdinals)
    {
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            writer.WriteStartObject();
            var sb = new StringBuilder(keys.Count * 16);
            for (var i = 0; i < keys.Count; i++) { sb.Append(keys[i].Field).Append(keys[i].Descending ? ":d;" : ":a;"); }
            writer.WriteString("s"u8, sb.ToString());
            writer.WriteStartArray("v"u8);
            for (var i = 0; i < keys.Count; i++)
            {
                var col = keyColumnOrdinals is not null ? keyColumnOrdinals[i] : keyOrdinal + i;
                switch (NativeSqlite.ColumnType(pStmt, col))
                {
                    case raw.SQLITE_INTEGER: writer.WriteNumberValue(NativeSqlite.ColumnInt64(pStmt, col)); break;
                    case raw.SQLITE_FLOAT:
                        var d = NativeSqlite.ColumnDouble(pStmt, col);
                        if (double.IsFinite(d)) { writer.WriteNumberValue(d); } else { writer.WriteStringValue(Convert.ToString(d, CultureInfo.InvariantCulture)); }
                        break;
                    case raw.SQLITE_TEXT: writer.WriteStringValue(NativeSqlite.ColumnTextSpan(pStmt, col)); break;
                    case raw.SQLITE_BLOB: writer.WriteStringValue(Convert.ToBase64String(NativeSqlite.ColumnBlobSpan(pStmt, col))); break;
                    default: writer.WriteNullValue(); break;
                }
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
        }
        finally { EngineJson.ReleaseFastWriter(writer); }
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
            else if (value is long l) { if (!Utf8Formatter.TryFormat(l, buffer.GetSpan(21), out var w)) { throw new UnreachableException(); } buffer.Advance(w); }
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
                else { var w = EngineJson.AcquireFastWriter(buffer); try { w.WriteStringValue(s); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); } }
            }
            else if (value is double d && double.IsFinite(d) && Utf8Formatter.TryFormat(d, buffer.GetSpan(32), out var dW)) { buffer.Advance(dW); }
            else if (value is double d2) { var w = EngineJson.AcquireFastWriter(buffer); try { w.WriteNumberValue(d2); w.Flush(); } finally { EngineJson.ReleaseFastWriter(w); } }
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
