using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal readonly struct TypedSqlValue
{
    public const byte KindNull = 0;
    public const byte KindInt64 = 1;
    public const byte KindDouble = 2;
    public const byte KindText = 3;
    public const byte KindUtf8Slice = 4;

    public readonly byte Kind;
    public readonly long IntValue;
    public readonly double DoubleValue;
    public readonly string? TextValue;
    public readonly int RawStart;
    public readonly int RawLength;

    public static TypedSqlValue Null => default;
    public static TypedSqlValue FromInt64(long v) => new(KindInt64, v, 0, null, 0, 0);
    public static TypedSqlValue FromDouble(double v) => new(KindDouble, 0, v, null, 0, 0);
    public static TypedSqlValue FromText(string v) => new(KindText, 0, 0, v, 0, 0);
    public static TypedSqlValue FromUtf8Slice(int start, int length) => new(KindUtf8Slice, 0, 0, null, start, length);

    public static TypedSqlValue FromObject(object? v) => v switch
    {
        null => Null,
        long l => FromInt64(l),
        double d => FromDouble(d),
        string s => FromText(s),
        int i => FromInt64(i),
        bool b => FromInt64(b ? 1L : 0L),
        _ => FromText(Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty),
    };

    private TypedSqlValue(byte kind, long i, double d, string? s, int start, int len) { Kind = kind; IntValue = i; DoubleValue = d; TextValue = s; RawStart = start; RawLength = len; }
}

public readonly record struct DocumentValidationError(string Message);

public readonly record struct PreparedDocument(
    string Id,
    IReadOnlyDictionary<string, object?> Columns,
    string ExtraJson,
    string FullDataJson,
    string SearchText)
{
    private readonly string _searchText = SearchText;
    private readonly object?[]? _columnValues;

    public string SearchText
    {
        get => !string.IsNullOrEmpty(_searchText) || SearchTextUtf8Length <= 0 ? _searchText : Encoding.UTF8.GetString(SearchTextUtf8!, 0, SearchTextUtf8Length);
        init => _searchText = value;
    }

    internal IReadOnlyDictionary<string, JsonElement>? MaterializedData { get; init; }
    internal object?[]? ColumnValues { get => _columnValues ?? MaterializeColumnValues(); init => _columnValues = value; }
    internal Dictionary<string, JsonElement>? Extras { get; init; }
    internal TypedSqlValue[]? TypedValues { get; init; }
    internal JsonElement SourcePayload { get; init; }
    internal bool HasSourcePayload { get; init; }
    internal ReadOnlyMemory<byte> SourceUtf8 { get; init; }
    internal bool TextValidated { get; init; }
    internal byte[]? SearchTextUtf8 { get; init; }
    internal int SearchTextUtf8Length { get; init; }

    internal ReadOnlySpan<byte> GetSourceUtf8Span() => !SourceUtf8.IsEmpty ? SourceUtf8.Span : (HasSourcePayload ? JsonMarshal.GetRawUtf8Value(SourcePayload) : default);

    private object?[]? MaterializeColumnValues()
    {
        var typed = TypedValues;
        if (typed is null) { return null; }
        var rawUtf8 = GetSourceUtf8Span();
        var result = new object?[typed.Length];
        for (var i = 0; i < typed.Length; i++)
        {
            ref readonly var tv = ref typed[i];
            result[i] = tv.Kind switch
            {
                TypedSqlValue.KindInt64 => tv.IntValue,
                TypedSqlValue.KindDouble => tv.DoubleValue,
                TypedSqlValue.KindText => tv.TextValue,
                TypedSqlValue.KindUtf8Slice => Encoding.UTF8.GetString(rawUtf8.Slice(tv.RawStart, tv.RawLength)),
                _ => null,
            };
        }
        return result;
    }
}

public readonly union PrepareDocumentOutcome(PreparedDocument, DocumentValidationError);

internal static partial class DocumentCodec
{
    public const string UnsetKey = "$unset";
    private const int MaxRetainedSearchBufferCapacity = 65536;
    private const int MaxSingleFtsScratchBytes = 16384;
    private const int MaxFiniteScanDepth = 64;
    [ThreadStatic] private static ArrayBufferWriter<byte>? _searchBuffer;
    [ThreadStatic] private static TypedSqlValue[]? _singleTypedBuf;
    [ThreadStatic] private static byte[]? _singleFtsBuf;

    private static readonly Dictionary<string, object?> EmptyColumns = new(0, StringComparer.Ordinal);

    public static PrepareDocumentOutcome PrepareForWrite(
        CollectionDefinition schema, string? explicitId, JsonElement input, bool isPartialUpdate, IReadOnlyDictionary<string, JsonElement>? existingData) =>
        PrepareForWrite(schema, explicitId, input, isPartialUpdate, existingData, null);

    public static PrepareDocumentOutcome PrepareForWrite(
        CollectionDefinition schema, string? explicitId, JsonElement input, bool isPartialUpdate, IReadOnlyDictionary<string, JsonElement>? existingData,
        TimeProvider? timeProvider, long unixTimeMs = -1) =>
        PrepareForWriteCore(schema, null, explicitId, input, isPartialUpdate, existingData, timeProvider, unixTimeMs);

    public static PrepareDocumentOutcome PrepareForWrite(
        CompiledCollection compiled, string? explicitId, JsonElement input, bool isPartialUpdate, IReadOnlyDictionary<string, JsonElement>? existingData,
        TimeProvider? timeProvider, long unixTimeMs = -1) =>
        !isPartialUpdate && compiled.Schema.Mode != CollectionMode.Schemaless
            ? PrepareTypedInsert(compiled, explicitId, input, timeProvider, unixTimeMs)
            : PrepareForWriteCore(compiled.Schema, compiled, explicitId, input, isPartialUpdate, existingData, timeProvider, unixTimeMs);

    private static ArrayBufferWriter<byte> AcquireSearchBuffer()
    {
        var buf = _searchBuffer;
        if (buf is null) { return new ArrayBufferWriter<byte>(256); }
        _searchBuffer = null; buf.ResetWrittenCount(); return buf;
    }

    private static void ReleaseSearchBuffer(ArrayBufferWriter<byte> buf) { if (buf.Capacity <= MaxRetainedSearchBufferCapacity) { buf.ResetWrittenCount(); _searchBuffer = buf; } }

    internal static void ClearSingleInsertScratch(int fieldCount) { if (_singleTypedBuf is { } buf && fieldCount > 0) { Array.Clear(buf, 0, Math.Min(fieldCount, buf.Length)); } }

    private static TypedSqlValue[] AcquireSingleTypedBuf(int fieldCount)
    {
        var buf = _singleTypedBuf;
        if (buf is null || buf.Length < fieldCount) { return _singleTypedBuf = new TypedSqlValue[fieldCount]; }
        Array.Clear(buf, 0, fieldCount); return buf;
    }

    private static byte[] CopySearchUtf8(ReadOnlySpan<byte> written, bool reuseScratch)
    {
        if (!reuseScratch || written.Length > MaxSingleFtsScratchBytes) { return written.ToArray(); }
        var buf = _singleFtsBuf;
        if (buf is null || buf.Length < written.Length) { _singleFtsBuf = buf = new byte[Math.Min(MaxSingleFtsScratchBytes, Math.Max(256, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)written.Length)))]; }
        written.CopyTo(buf); return buf;
    }

    private static bool TryResolveDocumentId(string? explicitId, string? payloadId, TimeProvider? timeProvider, long unixTimeMs, out string id)
    {
        if (explicitId is not null) { id = explicitId; return Identifiers.IsValidDocumentId(id); }
        if (payloadId is not null) { id = payloadId; return Identifiers.IsValidDocumentId(id); }
        id = FastUlid.NewString(unixTimeMs >= 0 ? unixTimeMs : (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds());
        return true;
    }

    internal static bool TryPrepareTypedInsertUtf8(
        CompiledCollection compiled, string? explicitId, ReadOnlyMemory<byte> payloadUtf8,
        TimeProvider? timeProvider, out PrepareDocumentOutcome outcome, long unixTimeMs = -1, bool reuseScratch = false)
    {
        if (compiled.Schema.Mode == CollectionMode.Schemaless) { outcome = default; return false; }
        var rawUtf8 = payloadUtf8.Span;
        if (rawUtf8.IsEmpty) { outcome = new DocumentValidationError("Invalid JSON payload."); return true; }
        return TryPrepareTypedInsertCore(compiled, explicitId, rawUtf8, payloadUtf8, default, hasSourcePayload: false, timeProvider, unixTimeMs, reuseScratch, out outcome);
    }

    private static PrepareDocumentOutcome PrepareTypedInsert(
        CompiledCollection compiled, string? explicitId, JsonElement input, TimeProvider? timeProvider, long unixTimeMs)
    {
        if (input.ValueKind != JsonValueKind.Object) { return new DocumentValidationError("Document payload must be a JSON object."); }
        TryPrepareTypedInsertCore(compiled, explicitId, JsonMarshal.GetRawUtf8Value(input), default, input, hasSourcePayload: true, timeProvider, unixTimeMs, reuseScratch: false, out var outcome);
        return outcome;
    }

    private static bool TryPrepareTypedInsertCore(
        CompiledCollection compiled, string? explicitId, ReadOnlySpan<byte> rawUtf8, ReadOnlyMemory<byte> sourceUtf8,
        JsonElement sourcePayload, bool hasSourcePayload, TimeProvider? timeProvider, long unixTimeMs, bool reuseScratch, out PrepareDocumentOutcome outcome)
    {
        var schema = compiled.Schema;
        var fields = schema.Fields;
        var fieldCount = fields.Count;
        var typedValues = fieldCount == 0 ? [] : (reuseScratch ? AcquireSingleTypedBuf(fieldCount) : new TypedSqlValue[fieldCount]);
        var seen = fieldCount <= 64 ? stackalloc bool[fieldCount] : new bool[fieldCount];
        Dictionary<string, JsonElement>? extras = null;
        string? payloadId = null;

        try
        {
            var reader = new Utf8JsonReader(rawUtf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) { outcome = new DocumentValidationError("Document payload must be a JSON object."); return true; }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) { break; }
                if (reader.TokenType != JsonTokenType.PropertyName) { outcome = new DocumentValidationError("Document payload must be a JSON object."); return true; }

                bool isId, isTs;
                var fIdx = -1;
                string? escapedName = null;
                if (!reader.ValueIsEscaped)
                {
                    var nameSpan = reader.ValueSpan;
                    isId = nameSpan.SequenceEqual("id"u8);
                    isTs = !isId && (nameSpan.SequenceEqual("createdAt"u8) || nameSpan.SequenceEqual("updatedAt"u8));
                    if (!isId && !isTs && !compiled.TryGetFieldIndexUtf8(nameSpan, out fIdx)) { fIdx = -1; }
                }
                else
                {
                    escapedName = reader.GetString()!;
                    isId = escapedName == "id";
                    isTs = escapedName is "createdAt" or "updatedAt";
                    if (!isId && !isTs && !compiled.FieldIndexMap.TryGetValue(escapedName, out fIdx)) { fIdx = -1; }
                }

                if (isId)
                {
                    if (!reader.Read()) { outcome = new DocumentValidationError("Document payload must be a JSON object."); return true; }
                    if (reader.TokenType == JsonTokenType.String) { payloadId = reader.GetString(); }
                    else if (reader.TokenType != JsonTokenType.Null) { outcome = new DocumentValidationError("Document field 'id' must be a string."); return true; }
                    continue;
                }
                if (isTs)
                {
                    if (!reader.Read()) { outcome = new DocumentValidationError("Document payload must be a JSON object."); return true; }
                    if (!TrySkipAndValidateFinite(ref reader, 0)) { outcome = new DocumentValidationError("Document payload contains a non-finite number."); return true; }
                    continue;
                }
                if (fIdx >= 0)
                {
                    if (!reader.Read()) { outcome = new DocumentValidationError("Document payload must be a JSON object."); return true; }
                    if (!TryCoerceTypedField(fields[fIdx], ref reader, rawUtf8, out var typedVal, out var errMsg)) { outcome = new DocumentValidationError(errMsg!); return true; }
                    seen[fIdx] = true;
                    typedValues[fIdx] = typedVal;
                }
                else if (schema.Mode == CollectionMode.Schema)
                {
                    outcome = new DocumentValidationError($"Unknown field '{escapedName ?? reader.GetString()!}' on strict Schema collection '{schema.Name}'.");
                    return true;
                }
                else if (!hasSourcePayload) { outcome = default; return false; }
                else
                {
                    var extraName = escapedName ?? reader.GetString()!;
                    if (!reader.Read()) { outcome = new DocumentValidationError("Document payload must be a JSON object."); return true; }
                    var extraVal = JsonElement.ParseValue(ref reader);
                    if (!AllNumbersFinite(extraVal, 0)) { outcome = new DocumentValidationError("Document payload contains a non-finite number."); return true; }
                    (extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[extraName] = EngineJson.NormalizeDetached(extraVal);
                }
            }

            if (!hasSourcePayload && reader.Read()) { outcome = new DocumentValidationError("Invalid JSON payload."); return true; }
        }
        catch (JsonException) { outcome = new DocumentValidationError("Invalid JSON payload."); return true; }

        if (!hasSourcePayload && rawUtf8.Contains((byte)'\\') && DocumentEngine.HasUnpairedSurrogateEscape(rawUtf8)) { outcome = new DocumentValidationError("Document payload contains an unpaired UTF-16 surrogate escape."); return true; }
        if (!TryResolveDocumentId(explicitId, payloadId, timeProvider, unixTimeMs, out var id)) { outcome = new DocumentValidationError(Identifiers.InvalidDocumentIdMessage); return true; }

        ArrayBufferWriter<byte>? searchBuf = compiled.HasSearchableFields ? AcquireSearchBuffer() : null;
        try
        {
            for (var i = 0; i < fieldCount; i++)
            {
                var f = fields[i];
                if (!seen[i])
                {
                    if (f.DefaultValue is not null)
                    {
                        if (compiled.HasDefault[i]) { typedValues[i] = TypedSqlValue.FromObject(compiled.DefaultValues[i]); }
                        else
                        {
                            switch (SchemaCompiler.CoerceDefault(f))
                            {
                                case SchemaValidationError err: outcome = new DocumentValidationError(err.Message); return true;
                                case DefaultLiteral literal: typedValues[i] = TypedSqlValue.FromObject(literal.Value); break;
                            }
                        }
                        if (f.Type is FieldType.Text or FieldType.Ref && typedValues[i].Kind == TypedSqlValue.KindText && typedValues[i].TextValue is { } defText && defText.Contains('\0')) { outcome = new DocumentValidationError($"Field '{f.Name}' contains a NUL character (U+0000); typed text fields cannot store it."); return true; }
                    }
                    else if (f.Required) { outcome = new DocumentValidationError($"Required field '{f.Name}' is missing."); return true; }
                    else { typedValues[i] = TypedSqlValue.Null; }
                }

                if (searchBuf is not null && f.Searchable && typedValues[i].Kind != TypedSqlValue.KindNull) { AppendSearchTypedValueUtf8(searchBuf, f.Type, in typedValues[i], rawUtf8); }
            }

            if (searchBuf is not null && compiled.Schema.SearchUndeclared != false && extras is not null) { foreach (var kvp in extras) { AppendSearchElementUtf8(searchBuf, kvp.Value, includeScalars: false); } }
            var extraJson = extras is null || extras.Count == 0 ? "{}" : EngineJson.SerializeObject(extras);
            var searchTextLen = searchBuf?.WrittenCount ?? 0; byte[]? searchTextUtf8 = searchTextLen > 0 ? CopySearchUtf8(searchBuf!.WrittenSpan, reuseScratch) : null;
            outcome = new PreparedDocument(id, EmptyColumns, extraJson, "{}", string.Empty)
            {
                TypedValues = typedValues, SourceUtf8 = sourceUtf8, SourcePayload = sourcePayload, HasSourcePayload = hasSourcePayload,
                TextValidated = true, Extras = extras, SearchTextUtf8 = searchTextUtf8, SearchTextUtf8Length = searchTextLen,
            };
            return true;
        }
        finally { if (searchBuf is not null) { ReleaseSearchBuffer(searchBuf); } }
    }

    internal static bool TryCoerceTypedField(
        FieldDefinition field, ref Utf8JsonReader reader, ReadOnlySpan<byte> rawUtf8, out TypedSqlValue value, out string? errorMessage)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            if (field.Required) { value = default; errorMessage = $"Required field '{field.Name}' cannot be null."; return false; }
            value = TypedSqlValue.Null; errorMessage = null; return true;
        }

        switch (field.Type)
        {
            case FieldType.Text:
            case FieldType.Ref:
                if (reader.TokenType != JsonTokenType.String) { value = default; errorMessage = $"Field '{field.Name}' must be a string."; return false; }
                if (!reader.ValueIsEscaped)
                {
                    var rawSlice = reader.ValueSpan;
                    if (rawSlice.IndexOf((byte)0) >= 0) { value = default; errorMessage = $"Field '{field.Name}' contains a NUL character (U+0000); typed text fields cannot store it."; return false; }
                    if (field.Type == FieldType.Text && CheckTextUtf8(field, rawSlice) is { } v) { value = default; errorMessage = v; return false; }
                    value = rawSlice.IsEmpty
                        ? TypedSqlValue.FromUtf8Slice(0, 0)
                        : TypedSqlValue.FromUtf8Slice((int)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(rawUtf8), ref MemoryMarshal.GetReference(rawSlice)), rawSlice.Length);
                    errorMessage = null; return true;
                }
                var decoded = reader.GetString()!;
                if (decoded.Contains('\0')) { value = default; errorMessage = $"Field '{field.Name}' contains a NUL character (U+0000); typed text fields cannot store it."; return false; }
                if (field.Type == FieldType.Text && SchemaCompiler.CheckConstraints(field, decoded) is { } dv) { value = default; errorMessage = dv; return false; }
                value = TypedSqlValue.FromText(decoded); errorMessage = null; return true;

            case FieldType.Whole:
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var whole)) { value = default; errorMessage = $"Field '{field.Name}' must be an integer."; return false; }
                if ((field.Min is not null || field.Max is not null) && CheckNumericRange(field, whole) is { } wv) { value = default; errorMessage = wv; return false; }
                value = TypedSqlValue.FromInt64(whole); errorMessage = null; return true;

            case FieldType.Real:
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out var real) || !double.IsFinite(real)) { value = default; errorMessage = $"Field '{field.Name}' must be a finite number."; return false; }
                if ((field.Min is not null || field.Max is not null) && CheckNumericRange(field, real) is { } rv) { value = default; errorMessage = rv; return false; }
                value = TypedSqlValue.FromDouble(real); errorMessage = null; return true;

            case FieldType.Bool:
                if (reader.TokenType == JsonTokenType.True) { value = TypedSqlValue.FromInt64(1L); errorMessage = null; return true; }
                if (reader.TokenType == JsonTokenType.False) { value = TypedSqlValue.FromInt64(0L); errorMessage = null; return true; }
                value = default; errorMessage = $"Field '{field.Name}' must be a boolean."; return false;

            case FieldType.DateTime:
                if (reader.TokenType != JsonTokenType.String) { value = default; errorMessage = $"Field '{field.Name}' must be an ISO-8601 date-time string."; return false; }
                if (!reader.ValueIsEscaped && IsCanonicalIsoUtcTimestamp(reader.ValueSpan))
                {
                    var dtSlice = reader.ValueSpan;
                    value = TypedSqlValue.FromUtf8Slice((int)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(rawUtf8), ref MemoryMarshal.GetReference(dtSlice)), dtSlice.Length);
                    errorMessage = null; return true;
                }
                if (reader.TryGetDateTimeOffset(out var dt) || DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt))
                {
                    value = TypedSqlValue.FromText(QueryCompiler.FormatTimestamp(dt)); errorMessage = null; return true;
                }
                value = default; errorMessage = $"Field '{field.Name}' must be an ISO-8601 date-time string."; return false;

            case FieldType.Json:
                var valStart = (int)reader.TokenStartIndex;
                if (!TrySkipAndValidateFinite(ref reader, 0)) { value = default; errorMessage = "Document payload contains a non-finite number."; return false; }
                value = TypedSqlValue.FromText(Encoding.UTF8.GetString(rawUtf8.Slice(valStart, (int)reader.BytesConsumed - valStart)));
                errorMessage = null; return true;

            default: throw new UnreachableException();
        }
    }

    internal static bool TrySkipAndValidateFinite(ref Utf8JsonReader reader, int depth)
    {
        if (depth > MaxFiniteScanDepth) { if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) { reader.Skip(); } return true; }
        switch (reader.TokenType)
        {
            case JsonTokenType.Number: return reader.TryGetInt64(out _) || (reader.TryGetDouble(out var real) && double.IsFinite(real));
            case JsonTokenType.StartObject:
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject) { return true; }
                    if (reader.TokenType == JsonTokenType.PropertyName && (!reader.Read() || !TrySkipAndValidateFinite(ref reader, depth + 1))) { return false; }
                }
                return false;
            case JsonTokenType.StartArray:
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray) { return true; }
                    if (!TrySkipAndValidateFinite(ref reader, depth + 1)) { return false; }
                }
                return false;
            default: return true;
        }
    }

    private static string? CheckNumericRange(FieldDefinition field, double value)
    {
        if (field.Min is { } min && value < min) { return $"Field '{field.Name}' must be greater than or equal to {min.ToString("R", CultureInfo.InvariantCulture)}."; }
        if (field.Max is { } max && value > max) { return $"Field '{field.Name}' must be less than or equal to {max.ToString("R", CultureInfo.InvariantCulture)}."; }
        return null;
    }

    private static string? CheckTextUtf8(FieldDefinition field, ReadOnlySpan<byte> utf8)
    {
        if (field.MinLength is not null || field.MaxLength is not null)
        {
            var length = CountUtf8Runes(utf8);
            if (field.MinLength is { } minLen && length < minLen) { return $"Field '{field.Name}' must be at least {minLen.ToString(CultureInfo.InvariantCulture)} characters long."; }
            if (field.MaxLength is { } maxLen && length > maxLen) { return $"Field '{field.Name}' must be at most {maxLen.ToString(CultureInfo.InvariantCulture)} characters long."; }
        }
        return field.AllowedValues is { Count: > 0 } allowed && !MatchesAllowedUtf8(utf8, allowed)
            ? $"Field '{field.Name}' must be one of: {string.Join(", ", allowed)}." : null;
    }

    private static int CountUtf8Runes(ReadOnlySpan<byte> utf8)
    {
        if (Ascii.IsValid(utf8)) { return utf8.Length; }
        var count = 0;
        for (var i = 0; i < utf8.Length; i++) { if ((utf8[i] & 0xC0) != 0x80) { count++; } }
        return count;
    }

    private static bool MatchesAllowedUtf8(ReadOnlySpan<byte> utf8, IReadOnlyList<string> allowed)
    {
        if (Ascii.IsValid(utf8))
        {
            for (var i = 0; i < allowed.Count; i++)
            {
                var c = allowed[i];
                if (c.Length != utf8.Length) { continue; }
                var match = true;
                for (var j = 0; j < utf8.Length; j++) { if (utf8[j] != c[j]) { match = false; break; } }
                if (match) { return true; }
            }
            return false;
        }
        var decoded = Encoding.UTF8.GetString(utf8);
        for (var i = 0; i < allowed.Count; i++) { if (string.Equals(allowed[i], decoded, StringComparison.Ordinal)) { return true; } }
        return false;
    }

    private static bool IsCanonicalIsoUtcTimestamp(ReadOnlySpan<byte> s)
    {
        if (s.Length != 28 || s[4] != (byte)'-' || s[7] != (byte)'-' || s[10] != (byte)'T' || s[13] != (byte)':' || s[16] != (byte)':' || s[19] != (byte)'.' || s[27] != (byte)'Z') { return false; }
        if (!TryDigits4(s, 0, out var y) || !TryDigits2(s, 5, out var mo) || !TryDigits2(s, 8, out var d)
            || !TryDigits2(s, 11, out var h) || !TryDigits2(s, 14, out var mi) || !TryDigits2(s, 17, out var sc)) { return false; }
        for (var i = 20; i < 27; i++) { if ((uint)(s[i] - '0') > 9u) { return false; } }
        return y is >= 1 and <= 9999 && mo is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, mo) && h <= 23 && mi <= 59 && sc <= 59;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDigits2(ReadOnlySpan<byte> s, int o, out int v)
    {
        uint d0 = (uint)(s[o] - '0'), d1 = (uint)(s[o + 1] - '0');
        v = (int)(d0 * 10 + d1);
        return (d0 | d1) <= 9u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDigits4(ReadOnlySpan<byte> s, int o, out int v)
    {
        uint d0 = (uint)(s[o] - '0'), d1 = (uint)(s[o + 1] - '0'), d2 = (uint)(s[o + 2] - '0'), d3 = (uint)(s[o + 3] - '0');
        v = (int)(d0 * 1000 + d1 * 100 + d2 * 10 + d3);
        return (d0 | d1 | d2 | d3) <= 9u;
    }

    private static void AppendSearchTypedValueUtf8(ArrayBufferWriter<byte> buf, FieldType type, in TypedSqlValue val, ReadOnlySpan<byte> rawUtf8)
    {
        switch (type)
        {
            case FieldType.Text or FieldType.DateTime or FieldType.Ref:
                if (val.Kind == TypedSqlValue.KindUtf8Slice) { AppendSearchTokenUtf8(buf, rawUtf8.Slice(val.RawStart, val.RawLength)); }
                else { AppendSearchTokenString(buf, val.TextValue); }
                break;
            case FieldType.Whole: AppendSearchInt64Utf8(buf, val.IntValue); break;
            case FieldType.Real: AppendSearchDoubleUtf8(buf, val.DoubleValue); break;
            case FieldType.Bool: AppendSearchTokenUtf8(buf, val.IntValue != 0 ? "true"u8 : "false"u8); break;
            case FieldType.Json: AppendSearchJsonStringUtf8(buf, val.TextValue!); break;
            default: throw new UnreachableException();
        }
    }

    private static void AppendSearchJsonStringUtf8(ArrayBufferWriter<byte> buf, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            var reader = new Utf8JsonReader(bytes);
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.String: if (!reader.ValueIsEscaped) { AppendSearchTokenUtf8(buf, reader.ValueSpan); } else { AppendSearchTokenString(buf, reader.GetString()); } break;
                    case JsonTokenType.Number: AppendSearchTokenUtf8(buf, reader.ValueSpan); break;
                    case JsonTokenType.True: AppendSearchTokenUtf8(buf, "true"u8); break;
                    case JsonTokenType.False: AppendSearchTokenUtf8(buf, "false"u8); break;
                }
            }
        }
        catch (JsonException) { AppendSearchTokenUtf8(buf, bytes); }
    }

    private static void AppendSearchElementUtf8(ArrayBufferWriter<byte> buf, JsonElement element, bool includeScalars)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String: AppendSearchTokenString(buf, element.GetString()); break;
            case JsonValueKind.Number when includeScalars: AppendSearchTokenUtf8(buf, JsonMarshal.GetRawUtf8Value(element)); break;
            case JsonValueKind.True when includeScalars: AppendSearchTokenUtf8(buf, "true"u8); break;
            case JsonValueKind.False when includeScalars: AppendSearchTokenUtf8(buf, "false"u8); break;
            case JsonValueKind.Object: foreach (var prop in element.EnumerateObject()) { AppendSearchElementUtf8(buf, prop.Value, includeScalars); } break;
            case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) { AppendSearchElementUtf8(buf, item, includeScalars); } break;
        }
    }

    private static void AppendSearchTokenUtf8(ArrayBufferWriter<byte> buf, ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty) { return; }
        var hasPrev = buf.WrittenCount > 0;
        var dst = buf.GetSpan(value.Length + (hasPrev ? 1 : 0));
        var pos = 0; if (hasPrev) { dst[pos++] = (byte)' '; }
        value.CopyTo(dst.Slice(pos)); buf.Advance(pos + value.Length);
    }

    private static void AppendSearchTokenString(ArrayBufferWriter<byte> buf, string? value)
    {
        if (string.IsNullOrEmpty(value)) { return; }
        var chars = value.AsSpan();
        var hasPrev = buf.WrittenCount > 0;
        var dst = buf.GetSpan(Encoding.UTF8.GetMaxByteCount(chars.Length) + (hasPrev ? 1 : 0));
        var pos = 0; if (hasPrev) { dst[pos++] = (byte)' '; }
        if (Utf8.FromUtf16(chars, dst.Slice(pos), out _, out var written) != OperationStatus.Done) { written = Encoding.UTF8.GetBytes(chars, dst.Slice(pos)); }
        buf.Advance(pos + written);
    }

    private static void AppendSearchInt64Utf8(ArrayBufferWriter<byte> buf, long value)
    {
        var hasPrev = buf.WrittenCount > 0;
        var dst = buf.GetSpan(22);
        var pos = 0; if (hasPrev) { dst[pos++] = (byte)' '; }
        if (!Utf8Formatter.TryFormat(value, dst.Slice(pos), out var written)) { throw new UnreachableException(); }
        buf.Advance(pos + written);
    }

    private static void AppendSearchDoubleUtf8(ArrayBufferWriter<byte> buf, double value)
    {
        var hasPrev = buf.WrittenCount > 0;
        var dst = buf.GetSpan(40);
        var pos = 0; if (hasPrev) { dst[pos++] = (byte)' '; }
        if (value.TryFormat(dst.Slice(pos), out var written, default, CultureInfo.InvariantCulture)) { buf.Advance(pos + written); return; }
        AppendSearchTokenString(buf, value.ToString(CultureInfo.InvariantCulture));
    }

    private static PrepareDocumentOutcome PrepareForWriteCore(
        CollectionDefinition schema, CompiledCollection? compiled, string? explicitId, JsonElement input,
        bool isPartialUpdate, IReadOnlyDictionary<string, JsonElement>? existingData, TimeProvider? timeProvider, long unixTimeMs)
    {
        if (input.ValueKind != JsonValueKind.Object) { return new DocumentValidationError("Document payload must be a JSON object."); }
        if (!AllNumbersFinite(input, 0)) { return new DocumentValidationError("Document payload contains a non-finite number."); }

        var detachedInput = input.Clone();
        var merged = new Dictionary<string, JsonElement>(isPartialUpdate && existingData is not null ? existingData.Count + 4 : schema.Fields.Count + 4, StringComparer.Ordinal);
        if (isPartialUpdate && existingData is not null) { foreach (var kvp in existingData) { merged[kvp.Key] = kvp.Value; } }

        string? payloadId = null;
        List<string>? unset = null;
        HashSet<string>? explicitKeys = null;
        foreach (var prop in detachedInput.EnumerateObject())
        {
            if (prop.Name == "id")
            {
                if (prop.Value.ValueKind == JsonValueKind.String) { payloadId = prop.Value.GetString(); }
                else if (prop.Value.ValueKind != JsonValueKind.Null) { return new DocumentValidationError("Document field 'id' must be a string."); }
                continue;
            }
            if (prop.Name is "createdAt" or "updatedAt") { continue; }
            if (isPartialUpdate && prop.Name == UnsetKey)
            {
                var unsetOutcome = ReadUnset(prop.Value);
                if (unsetOutcome.Error is { } unsetError) { return unsetError; }
                unset = unsetOutcome.Keys;
                continue;
            }
            if (isPartialUpdate) { (explicitKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(prop.Name); }
            merged[prop.Name] = EngineJson.NormalizeDetached(prop.Value);
        }

        if (unset is not null)
        {
            if (explicitKeys is not null) { for (var i = 0; i < unset.Count; i++) { if (explicitKeys.Contains(unset[i])) { return new DocumentValidationError($"Field '{unset[i]}' cannot be both set and included in '{UnsetKey}' in the same patch."); } } }
            if (ApplyUnset(schema, compiled?.FieldMap, merged, unset) is { } unsetFailure) { return unsetFailure; }
        }
        if (!TryResolveDocumentId(explicitId, payloadId, timeProvider, unixTimeMs, out var id)) { return new DocumentValidationError(Identifiers.InvalidDocumentIdMessage); }
        if (schema.Mode == CollectionMode.Schemaless) { return new PreparedDocument(id, EmptyColumns, "{}", EngineJson.SerializeObject(merged), ComputeSearchText(schema, compiled, merged)) { MaterializedData = merged }; }

        var fieldMap = compiled?.FieldMap ?? BuildFieldMap(schema);
        var columns = new Dictionary<string, object?>(schema.Fields.Count, StringComparer.Ordinal);
        Dictionary<string, JsonElement>? extras = null;
        foreach (var kvp in merged)
        {
            if (fieldMap.TryGetValue(kvp.Key, out var fieldDef))
            {
                var error = CoerceField(fieldDef, kvp.Value) switch { CoercedValue ok => AssignColumn(columns, fieldDef.Name, ok.Value), DocumentValidationError err => (DocumentValidationError?)err };
                if (error is { } failed) { return failed; }
            }
            else if (schema.Mode == CollectionMode.Schema) { return new DocumentValidationError($"Unknown field '{kvp.Key}' on strict Schema collection '{schema.Name}'."); }
            else { (extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[kvp.Key] = kvp.Value; }
        }

        var fieldCount = schema.Fields.Count;
        var columnValues = new object?[fieldCount];
        var materialized = new Dictionary<string, JsonElement>(fieldCount + (extras?.Count ?? 0), StringComparer.Ordinal);
        for (var i = 0; i < fieldCount; i++)
        {
            var f = schema.Fields[i];
            if (!columns.TryGetValue(f.Name, out var existingVal))
            {
                if (f.DefaultValue is not null)
                {
                    if (compiled is not null && compiled.HasDefault[i])
                    {
                        var defVal = compiled.DefaultValues[i];
                        columns[f.Name] = defVal; columnValues[i] = defVal; materialized[f.Name] = compiled.DefaultElements[i];
                    }
                    else if ((SchemaCompiler.CoerceDefault(f) switch
                    {
                        DefaultLiteral literal => AssignDefault(columns, columnValues, i, materialized, f, literal.Value),
                        SchemaValidationError err => new DocumentValidationError(err.Message),
                    }) is { } failedDefault) { return failedDefault; }
                }
                else if (f.Required) { return new DocumentValidationError($"Required field '{f.Name}' is missing."); }
                else { columns[f.Name] = null; columnValues[i] = null; materialized[f.Name] = EngineJson.NullElement; }
            }
            else if (f.Required && existingVal is null) { return new DocumentValidationError($"Required field '{f.Name}' cannot be null."); }
            else { columnValues[i] = existingVal; materialized[f.Name] = MaterializeWrittenField(f, existingVal, merged); }
        }

        if (extras is not null) { foreach (var kvp in extras) { materialized[kvp.Key] = kvp.Value; } }
        var extraJson = extras is null || extras.Count == 0 ? "{}" : EngineJson.SerializeObject(extras);
        return new PreparedDocument(id, columns, extraJson, "{}", ComputeSearchText(schema, compiled, materialized)) { MaterializedData = materialized, ColumnValues = columnValues, Extras = extras };
    }

    internal readonly record struct CoercedValue(object? Value);
    internal readonly union CoerceOutcome(CoercedValue, DocumentValidationError);

    public static bool AllNumbersFinite(JsonElement element, int depth)
    {
        if (depth > MaxFiniteScanDepth) { return true; }
        switch (element.ValueKind)
        {
            case JsonValueKind.Number: return element.TryGetInt64(out _) || element.TryGetDouble(out var real) && double.IsFinite(real);
            case JsonValueKind.Object: foreach (var p in element.EnumerateObject()) { if (!AllNumbersFinite(p.Value, depth + 1)) { return false; } } return true;
            case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) { if (!AllNumbersFinite(item, depth + 1)) { return false; } } return true;
            default: return true;
        }
    }

    internal static CoerceOutcome CoerceField(FieldDefinition field, JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return field.Required ? new DocumentValidationError($"Required field '{field.Name}' cannot be null.") : new CoercedValue(null);
        }

        CoerceOutcome coerced = field.Type switch
        {
            FieldType.Text or FieldType.Ref => value.ValueKind == JsonValueKind.String ? new CoercedValue(value.GetString()) : new DocumentValidationError($"Field '{field.Name}' must be a string."),
            FieldType.Whole => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var i) ? new CoercedValue(i) : new DocumentValidationError($"Field '{field.Name}' must be an integer."),
            FieldType.Real => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var real) && double.IsFinite(real) ? new CoercedValue(real) : new DocumentValidationError($"Field '{field.Name}' must be a finite number."),
            FieldType.Bool => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? new CoercedValue(value.GetBoolean() ? 1L : 0L) : new DocumentValidationError($"Field '{field.Name}' must be a boolean."),
            FieldType.DateTime => value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? new CoercedValue(QueryCompiler.FormatTimestamp(dt)) : new DocumentValidationError($"Field '{field.Name}' must be an ISO-8601 date-time string."),
            FieldType.Json => new CoercedValue(value.GetRawText()),
            _ => throw new UnreachableException(),
        };

        return coerced switch
        {
            DocumentValidationError err => err,
            CoercedValue ok => SchemaCompiler.CheckConstraints(field, ok.Value) is { } violation ? new DocumentValidationError(violation) : ok,
        };
    }

    private static Dictionary<string, FieldDefinition> BuildFieldMap(CollectionDefinition schema)
    {
        var map = new Dictionary<string, FieldDefinition>(schema.Fields.Count, StringComparer.Ordinal);
        for (var i = 0; i < schema.Fields.Count; i++) { map[schema.Fields[i].Name] = schema.Fields[i]; }
        return map;
    }

    private static DocumentValidationError? AssignColumn(Dictionary<string, object?> columns, string name, object? value) { columns[name] = value; return null; }

    private static DocumentValidationError? AssignDefault(
        Dictionary<string, object?> columns, object?[] columnValues, int index, Dictionary<string, JsonElement> materialized, FieldDefinition field, object? value)
    {
        columns[field.Name] = value; columnValues[index] = value;
        materialized[field.Name] = value is null ? EngineJson.NullElement
            : field.Type == FieldType.Bool ? (value is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement)
            : field.Type == FieldType.Json && value is string raw ? ParseOrString(raw) : EngineJson.ToElement(value);
        return null;
    }

    private static JsonElement MaterializeWrittenField(FieldDefinition field, object? coercedValue, Dictionary<string, JsonElement> merged)
    {
        if (coercedValue is null) { return EngineJson.NullElement; }
        if (field.Type == FieldType.Bool) { return coercedValue is long flag && flag != 0 ? EngineJson.TrueElement : EngineJson.FalseElement; }
        if (field.Type == FieldType.DateTime && coercedValue is string normalized)
        {
            return merged.TryGetValue(field.Name, out var existing) && existing.ValueKind == JsonValueKind.String && string.Equals(existing.GetString(), normalized, StringComparison.Ordinal)
                ? existing : EngineJson.ToElement(normalized);
        }
        return merged.TryGetValue(field.Name, out var orig) ? orig : EngineJson.ToElement(coercedValue);
    }

    private static JsonElement ParseOrString(string raw)
    {
        try { return EngineJson.NormalizeDetached(EngineJson.ParseStandalone(Encoding.UTF8.GetBytes(raw))); }
        catch (JsonException) { return EngineJson.ToElement(raw); }
    }

    public static string ComputeSearchText(CollectionDefinition schema, IReadOnlyDictionary<string, JsonElement> data) => ComputeSearchText(schema, null, data);
    public static string ComputeSearchText(CompiledCollection compiled, IReadOnlyDictionary<string, JsonElement> data) => ComputeSearchText(compiled.Schema, compiled, data);

    private static string ComputeSearchText(CollectionDefinition schema, CompiledCollection? compiled, IReadOnlyDictionary<string, JsonElement> data)
    {
        if ((compiled is not null && !compiled.HasSearchableFields) || data.Count == 0) { return string.Empty; }
        var sb = new StringBuilder();
        if (schema.Mode == CollectionMode.Schemaless && schema.SearchUndeclared == false) { return string.Empty; }
        if (schema.Mode == CollectionMode.Schemaless) { foreach (var kvp in data) { AppendSearchValue(sb, kvp.Value, includeScalars: false); } return sb.ToString(); }
        var declared = compiled?.FieldMap ?? BuildFieldMap(schema);
        foreach (var kvp in data)
        {
            if (declared.TryGetValue(kvp.Key, out var field)) { if (field.Searchable) { AppendSearchValue(sb, kvp.Value, includeScalars: true); } }
            else if (schema.Mode == CollectionMode.Hybrid && schema.SearchUndeclared != false) { AppendSearchValue(sb, kvp.Value, includeScalars: false); }
        }
        return sb.ToString();
    }

    internal readonly record struct UnsetRead(List<string>? Keys, DocumentValidationError? Error);

    internal static UnsetRead ReadUnset(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) { return new UnsetRead(null, new DocumentValidationError($"'{UnsetKey}' must be an array of field names.")); }
        var keys = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } key) { return new UnsetRead(null, new DocumentValidationError($"'{UnsetKey}' entries must be non-empty field names.")); }
            if (key is "id" or "createdAt" or "updatedAt") { return new UnsetRead(null, new DocumentValidationError($"System field '{key}' cannot be unset.")); }
            keys.Add(key);
        }
        return new UnsetRead(keys, null);
    }

    private static DocumentValidationError? ApplyUnset(
        CollectionDefinition schema, Dictionary<string, FieldDefinition>? fieldMap, Dictionary<string, JsonElement> merged, List<string> keys)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            FieldDefinition? declared;
            if (fieldMap is not null) { fieldMap.TryGetValue(key, out declared); }
            else { declared = schema.Fields.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.Ordinal)); }
            if (declared is not null)
            {
                if (declared.Required) { return new DocumentValidationError($"Required field '{key}' cannot be unset."); }
                merged[key] = EngineJson.NullElement; continue;
            }
            if (schema.Mode == CollectionMode.Schema) { return new DocumentValidationError($"Unknown field '{key}' on strict Schema collection '{schema.Name}'."); }
            merged.Remove(key);
        }
        return null;
    }

    internal static void AppendSearchValue(StringBuilder sb, JsonElement element, bool includeScalars)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String: AppendToken(sb, element.GetString()); break;
            case JsonValueKind.Number when includeScalars: AppendToken(sb, element.GetRawText()); break;
            case JsonValueKind.True when includeScalars: AppendToken(sb, "true"); break;
            case JsonValueKind.False when includeScalars: AppendToken(sb, "false"); break;
            case JsonValueKind.Object: foreach (var prop in element.EnumerateObject()) { AppendSearchValue(sb, prop.Value, includeScalars); } break;
            case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) { AppendSearchValue(sb, item, includeScalars); } break;
        }
    }

    internal static void AppendToken(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value)) { return; }
        if (sb.Length > 0) { sb.Append(' '); }
        sb.Append(value);
    }
}
