using System.Globalization;
using System.Text;
using System.Collections;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;

namespace TerraScale;

internal sealed class LiveAggregateRow : IReadOnlyDictionary<string, JsonElement>
{
    private const byte EscapeByte = (byte)'\\';

    private readonly JsonElement _row;
    private readonly ReadOnlyMemory<byte> _rawRow;
    private readonly bool _hasRaw;
    private Dictionary<string, JsonElement>? _materialized;

    private LiveAggregateRow(JsonElement row) => _row = row;

    private LiveAggregateRow(ReadOnlyMemory<byte> rawRow)
    {
        _rawRow = rawRow;
        _hasRaw = true;
    }

    public int Count => Materialized.Count;

    public IEnumerable<string> Keys => Materialized.Keys;

    public IEnumerable<JsonElement> Values => Materialized.Values;

    public JsonElement this[string key] =>
        TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");

    private Dictionary<string, JsonElement> Materialized
    {
        get
        {
            if (Volatile.Read(ref _materialized) is { } existing)
            {
                return existing;
            }
            var source = _hasRaw ? JsonElement.Parse(_rawRow.Span) : _row;
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in source.EnumerateObject())
            {
                values[property.Name] = property.Value;
            }
            return Interlocked.CompareExchange(ref _materialized, values, null) ?? values;
        }
    }

    public static bool NamesValid(JsonElement rows)
    {
        var raw = JsonMarshal.GetRawUtf8Value(rows);
        return !raw.Contains(EscapeByte) && Utf8.IsValid(raw);
    }

    public static bool NamesValidUtf8(ReadOnlySpan<byte> raw) =>
        !raw.Contains(EscapeByte) && Utf8.IsValid(raw);

    public static void ValidateNames(JsonElement row)
    {
        foreach (var property in row.EnumerateObject())
        {
            var name = JsonMarshal.GetRawUtf8PropertyName(property);
            if (name.Contains(EscapeByte) || !Utf8.IsValid(name))
            {
                _ = property.Name;
            }
        }
    }

    public static LiveAggregateRow FromOwned(JsonElement ownedRow) => new(ownedRow);

    public static LiveAggregateRow FromRawUtf8(ReadOnlyMemory<byte> rawRow) => new(rawRow);

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool TryGetValue(string key, out JsonElement value)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Volatile.Read(ref _materialized) is { } materialized)
        {
            return materialized.TryGetValue(key, out value);
        }
        if (key.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF'))
        {
            return Materialized.TryGetValue(key, out value);
        }
        if (_hasRaw)
        {
            return TryGetFromRaw(_rawRow.Span, key, out value);
        }
        return _row.TryGetProperty(key, out value);
    }

    public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() => Materialized.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static bool TryGetFromRaw(ReadOnlySpan<byte> raw, string key, out JsonElement value)
    {
        var reader = new Utf8JsonReader(raw);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            value = default;
            return false;
        }
        var found = false;
        value = default;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                break;
            }
            var match = reader.ValueTextEquals(key);
            if (!reader.Read())
            {
                break;
            }
            if (match)
            {
                found = true;
                value = reader.TokenType switch
                {
                    JsonTokenType.Null => LiveWire.NullElement,
                    JsonTokenType.True => LiveWire.TrueElement,
                    JsonTokenType.False => LiveWire.FalseElement,
                    _ => SliceElement(ref reader, raw),
                };
            }
            else
            {
                reader.Skip();
            }
        }
        return found;
    }

    [ThreadStatic]
    private static byte[]? t_lastStringBytes;

    [ThreadStatic]
    private static JsonElement t_lastStringElement;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static JsonElement SliceElement(ref Utf8JsonReader reader, ReadOnlySpan<byte> raw)
    {
        var start = checked((int)reader.TokenStartIndex);
        if (reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped)
        {
            var span = reader.ValueSpan;
            if (t_lastStringBytes is { } cached && span.SequenceEqual(cached))
            {
                return t_lastStringElement;
            }
            var endStr = checked((int)reader.BytesConsumed);
            var parsed = JsonElement.Parse(raw.Slice(start, endStr - start));
            if (span.Length <= 128)
            {
                t_lastStringBytes = span.ToArray();
                t_lastStringElement = parsed;
            }
            return parsed;
        }
        reader.Skip();
        var end = checked((int)reader.BytesConsumed);
        return JsonElement.Parse(raw.Slice(start, end - start));
    }
}

internal sealed class LiveAggregateRows : IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>
{
    private readonly JsonElement _array;
    private readonly byte[]? _rawUtf8;
    private readonly int _rawOffset;
    private readonly int _rawLength;
    private readonly int _firstRowStart;
    private readonly int _firstRowLength;
    private readonly int _count;
    private LiveAggregateRow? _first;
    private LiveAggregateRow[]? _rows;

    internal LiveAggregateRows(JsonElement ownedArray, int count)
    {
        _array = ownedArray;
        _count = count;
    }

    internal LiveAggregateRows(byte[] rawUtf8, int rawOffset, int rawLength, int count, int firstRowStart, int firstRowLength)
    {
        _rawUtf8 = rawUtf8;
        _rawOffset = rawOffset;
        _rawLength = rawLength;
        _count = count;
        _firstRowStart = firstRowStart;
        _firstRowLength = firstRowLength;
    }

    public int Count => _count;

    internal ReadOnlySpan<byte> RawUtf8 => _rawUtf8 is { } raw ? raw.AsSpan(_rawOffset, _rawLength) : JsonMarshal.GetRawUtf8Value(_array);

    public IReadOnlyDictionary<string, JsonElement> this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            if (Volatile.Read(ref _rows) is { } materialized)
            {
                return materialized[index];
            }
            if (index == 0)
            {
                return Volatile.Read(ref _first) ?? MaterializeFirst();
            }
            return MaterializeAll()[index];
        }
    }

    public IEnumerator<IReadOnlyDictionary<string, JsonElement>> GetEnumerator() =>
        ((IEnumerable<IReadOnlyDictionary<string, JsonElement>>)MaterializeAll()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private LiveAggregateRow MaterializeFirst()
    {
        LiveAggregateRow created;
        if (_rawUtf8 is { } raw && _firstRowLength > 0)
        {
            created = LiveAggregateRow.FromRawUtf8(raw.AsMemory(_rawOffset + _firstRowStart, _firstRowLength));
        }
        else
        {
            using var enumerator = _array.EnumerateArray();
            enumerator.MoveNext();
            created = LiveAggregateRow.FromOwned(enumerator.Current);
        }
        return Interlocked.CompareExchange(ref _first, created, null) ?? created;
    }

    private LiveAggregateRow[] MaterializeAll()
    {
        if (Volatile.Read(ref _rows) is { } existing)
        {
            return existing;
        }
        var array = _rawUtf8 is { } raw ? JsonElement.Parse(raw.AsSpan(_rawOffset, _rawLength)) : _array;
        var rows = new LiveAggregateRow[_count];
        var first = Volatile.Read(ref _first);
        var i = 0;
        foreach (var element in array.EnumerateArray())
        {
            rows[i] = i == 0 && first is not null ? first : LiveAggregateRow.FromOwned(element);
            i++;
        }
        return Interlocked.CompareExchange(ref _rows, rows, null) ?? rows;
    }
}

internal static partial class LiveWire
{
    private ref partial struct Utf8FrameReader
    {
        private IReadOnlyList<string>? ReadRemoved()
        {
            if (_reader.TokenType == JsonTokenType.Null)
            {
                return Array.Empty<string>();
            }
            if (_reader.TokenType != JsonTokenType.StartArray)
            {
                return Fail<IReadOnlyList<string>>("The live query 'rm' member must be an array.");
            }
            List<string>? items = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (_reader.TokenType != JsonTokenType.String || _reader.GetString() is not { Length: > 0 } id)
                {
                    return Fail<IReadOnlyList<string>>("Removed row ids must be strings.");
                }
                (items ??= []).Add(id);
            }
            return items ?? (IReadOnlyList<string>)Array.Empty<string>();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private IReadOnlyList<LiveRowChange>? ReadChanged()
        {
            if (_reader.TokenType == JsonTokenType.Null)
            {
                return Array.Empty<LiveRowChange>();
            }
            if (_reader.TokenType != JsonTokenType.StartArray)
            {
                return Fail<IReadOnlyList<LiveRowChange>>("The live query 'chg' member must be an array.");
            }
            List<LiveRowChange>? items = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (ReadChange() is not { } item)
                {
                    return null;
                }
                (items ??= []).Add(item);
            }
            return items ?? (IReadOnlyList<LiveRowChange>)Array.Empty<LiveRowChange>();
        }

        [ThreadStatic]
        private static List<LiveRawPatch>? t_rawPatches;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private LiveRowChange? ReadChange()
        {
            if (_reader.TokenType != JsonTokenType.StartArray)
            {
                return Fail<LiveRowChange>("Each changed row must be an array of [id, hash, patches].");
            }
            if (!_reader.Read() || _reader.TokenType != JsonTokenType.String || _reader.GetString() is not { Length: > 0 } id)
            {
                return Fail<LiveRowChange>("Each changed row must be an array of [id, hash, patches].");
            }
            if (!_reader.Read() || _reader.TokenType != JsonTokenType.String)
            {
                return Fail<LiveRowChange>("Each changed row must be an array of [id, hash, patches].");
            }
            var hash = _reader.GetString() ?? string.Empty;
            var rawPatches = t_rawPatches;
            if (rawPatches is not null)
            {
                rawPatches.Clear();
            }
            List<LiveFieldPatch>? pubPatches = null;
            if (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (_reader.TokenType == JsonTokenType.StartArray)
                {
                    while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (!ReadPatch(ref rawPatches, ref pubPatches))
                        {
                            t_rawPatches = rawPatches;
                            return null;
                        }
                    }
                }
                else if (_reader.TokenType != JsonTokenType.Null)
                {
                    t_rawPatches = rawPatches;
                    return Fail<LiveRowChange>($"The patches of row '{id}' must be an array.");
                }
                while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
                {
                    _reader.Skip();
                }
            }
            LiveRawPatch[]? patchArray = null;
            if (rawPatches is { Count: > 0 })
            {
                patchArray = rawPatches.ToArray();
                rawPatches.Clear();
            }
            t_rawPatches = rawPatches;
            return new LiveRowChange(
                id,
                hash,
                pubPatches ?? (IReadOnlyList<LiveFieldPatch>)Array.Empty<LiveFieldPatch>(),
                patchArray);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private bool ReadPatch(ref List<LiveRawPatch>? rawPatches, ref List<LiveFieldPatch>? pubPatches)
        {
            if (_reader.TokenType != JsonTokenType.StartArray)
            {
                Error ??= "Each field patch must be an array of [op, path, value?].";
                return false;
            }
            if (!_reader.Read() || _reader.TokenType != JsonTokenType.String)
            {
                Error ??= "Each field patch must be an array of [op, path, value?].";
                return false;
            }
            var opSpan = _reader.ValueSpan;
            var isSet = opSpan.Length == 1 && opSpan[0] == (byte)'=';
            var isRemove = opSpan.Length == 1 && opSpan[0] == (byte)'-';
            if (!isSet && !isRemove)
            {
                Error ??= $"Unknown field patch operation '{_reader.GetString()}'.";
                return false;
            }
            if (!_reader.Read() || _reader.TokenType != JsonTokenType.StartArray)
            {
                Error ??= "Field patch paths must be non-empty arrays.";
                return false;
            }
            var kind = LivePatchPathKind.Custom;
            var fieldOffset = 0;
            var fieldLength = 0;
            string[]? pathArr = null;
            List<string>? pathList = null;
            var segCount = 0;
            var seg0Offset = 0;
            var seg0Length = 0;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (_reader.TokenType == JsonTokenType.String)
                {
                    var sOffset = checked((int)_reader.TokenStartIndex) + 1;
                    var sLength = _reader.ValueSpan.Length;
                    if (segCount == 0)
                    {
                        seg0Offset = sOffset;
                        seg0Length = sLength;
                        if (!_reader.ValueIsEscaped && !_materializePatches)
                        {
                            if (_reader.ValueSpan.SequenceEqual("data"u8))
                            {
                                kind = LivePatchPathKind.DataRoot;
                            }
                            else if (_reader.ValueSpan.SequenceEqual("updatedAt"u8))
                            {
                                kind = LivePatchPathKind.UpdatedAt;
                            }
                            else if (_reader.ValueSpan.SequenceEqual("createdAt"u8))
                            {
                                kind = LivePatchPathKind.CreatedAt;
                            }
                            else if (_reader.ValueSpan.SequenceEqual("id"u8))
                            {
                                kind = LivePatchPathKind.Id;
                            }
                            else
                            {
                                kind = LivePatchPathKind.Custom;
                            }
                        }
                        else
                        {
                            (pathList ??= []).Add(_reader.GetString() ?? string.Empty);
                        }
                    }
                    else if (segCount == 1 && kind == LivePatchPathKind.DataRoot && !_reader.ValueIsEscaped && !_materializePatches)
                    {
                        kind = LivePatchPathKind.DataField;
                        fieldOffset = sOffset;
                        fieldLength = sLength;
                    }
                    else
                    {
                        if (pathList is null)
                        {
                            pathList = [Encoding.UTF8.GetString(_span.Slice(seg0Offset, seg0Length))];
                            if (segCount == 2 && kind == LivePatchPathKind.DataField)
                            {
                                pathList.Add(Encoding.UTF8.GetString(_span.Slice(fieldOffset, fieldLength)));
                            }
                        }
                        kind = LivePatchPathKind.Custom;
                        pathList.Add(_reader.GetString() ?? string.Empty);
                    }
                    segCount++;
                }
                else if (_reader.TokenType == JsonTokenType.Number && _reader.TryGetInt32(out var idx) && idx >= 0)
                {
                    if (pathList is null && segCount > 0)
                    {
                        pathList = [Encoding.UTF8.GetString(_span.Slice(seg0Offset, seg0Length))];
                        if (segCount == 2 && kind == LivePatchPathKind.DataField)
                        {
                            pathList.Add(Encoding.UTF8.GetString(_span.Slice(fieldOffset, fieldLength)));
                        }
                    }
                    kind = LivePatchPathKind.Custom;
                    (pathList ??= []).Add(idx.ToString(CultureInfo.InvariantCulture));
                    segCount++;
                }
                else
                {
                    Error ??= "Field patch path segments must be strings or non-negative integers.";
                    return false;
                }
            }
            if (segCount == 0)
            {
                Error ??= "Field patch paths must be non-empty arrays.";
                return false;
            }
            var valOffset = 0;
            var valLength = 0;
            var valToken = JsonTokenType.Null;
            if (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                valToken = _reader.TokenType;
                valOffset = checked((int)_reader.TokenStartIndex);
                _reader.Skip();
                valLength = checked((int)_reader.BytesConsumed) - valOffset;
                while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
                {
                    _reader.Skip();
                }
            }
            if (_materializePatches)
            {
                var p = pathList ?? [Encoding.UTF8.GetString(_span.Slice(seg0Offset, seg0Length))];
                if (isSet)
                {
                    var elem = valLength == 0
                        ? NullElement
                        : valToken switch
                        {
                            JsonTokenType.Null => NullElement,
                            JsonTokenType.True => TrueElement,
                            JsonTokenType.False => FalseElement,
                            _ => JsonElement.Parse(_span.Slice(valOffset, valLength)),
                        };
                    (pubPatches ??= []).Add(new LiveFieldSet(p, elem));
                }
                else
                {
                    (pubPatches ??= []).Add(new LiveFieldRemoved(p));
                }
            }
            if (pathList is not null && kind == LivePatchPathKind.Custom)
            {
                pathArr = pathList.ToArray();
            }
            (rawPatches ??= []).Add(new LiveRawPatch(isSet, kind, fieldOffset, fieldLength, pathArr, valOffset, valLength, valToken));
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private IReadOnlyList<LiveWireRow>? ReadPut()
        {
            if (_reader.TokenType == JsonTokenType.Null)
            {
                return Array.Empty<LiveWireRow>();
            }
            if (_reader.TokenType != JsonTokenType.StartArray)
            {
                return Fail<IReadOnlyList<LiveWireRow>>("The live query 'put' member must be an array.");
            }
            List<LiveWireRow>? items = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (ReadRow() is not { } item)
                {
                    return null;
                }
                (items ??= []).Add(item);
            }
            return items ?? (IReadOnlyList<LiveWireRow>)Array.Empty<LiveWireRow>();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private LiveWireRow? ReadRow()
        {
            if (_reader.TokenType != JsonTokenType.StartObject)
            {
                return Fail<LiveWireRow>("Each put row must be an object with string 'id' and 'h' members.");
            }
            string? id = null;
            string? hash = null;
            DateTimeOffset createdAt = default;
            DateTimeOffset updatedAt = default;
            byte[]? dataBytes = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndObject)
            {
                var prop = _reader.ValueSpan;
                if (!_reader.Read())
                {
                    return Fail<LiveWireRow>("The live event data is not valid JSON.");
                }
                if (prop.Length == 1 && prop[0] == (byte)'h')
                {
                    hash = _reader.TokenType == JsonTokenType.String ? _reader.GetString() : null;
                }
                else if (prop.Length == 2 && prop[0] == (byte)'i' && prop[1] == (byte)'d')
                {
                    id = _reader.TokenType == JsonTokenType.String ? _reader.GetString() : null;
                }
                else if (prop.SequenceEqual("data"u8))
                {
                    if (_reader.TokenType == JsonTokenType.Null)
                    {
                        dataBytes = null;
                    }
                    else if (_reader.TokenType == JsonTokenType.StartObject)
                    {
                        var ds = checked((int)_reader.TokenStartIndex);
                        _reader.Skip();
                        var de = checked((int)_reader.BytesConsumed);
                        dataBytes = _span.Slice(ds, de - ds).ToArray();
                    }
                    else
                    {
                        return Fail<LiveWireRow>($"The data of row '{id}' must be an object.");
                    }
                }
                else if (prop.SequenceEqual("createdAt"u8))
                {
                    if (_reader.TokenType == JsonTokenType.String)
                    {
                        _reader.TryGetDateTimeOffset(out createdAt);
                    }
                    else
                    {
                        _reader.Skip();
                    }
                }
                else if (prop.SequenceEqual("updatedAt"u8))
                {
                    if (_reader.TokenType == JsonTokenType.String)
                    {
                        _reader.TryGetDateTimeOffset(out updatedAt);
                    }
                    else
                    {
                        _reader.Skip();
                    }
                }
                else
                {
                    _reader.Skip();
                }
            }
            if (id is not { Length: > 0 } || hash is null)
            {
                return Fail<LiveWireRow>("Each put row must be an object with string 'id' and 'h' members.");
            }
            return new LiveWireRow(new LiveRawDocument(id, createdAt, updatedAt, dataBytes), hash);
        }

        private IReadOnlyList<LiveRowMove>? ReadMoved()
        {
            if (_reader.TokenType == JsonTokenType.Null)
            {
                return Array.Empty<LiveRowMove>();
            }
            if (_reader.TokenType != JsonTokenType.StartArray)
            {
                return Fail<IReadOnlyList<LiveRowMove>>("The live query 'mv' member must be an array.");
            }
            List<LiveRowMove>? items = null;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (_reader.TokenType != JsonTokenType.StartArray
                    || !_reader.Read()
                    || _reader.TokenType != JsonTokenType.String
                    || _reader.GetString() is not { Length: > 0 } id)
                {
                    return Fail<IReadOnlyList<LiveRowMove>>("Each move must be an array of [id, afterId].");
                }
                string? afterId = null;
                if (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
                {
                    if (_reader.TokenType == JsonTokenType.String)
                    {
                        if (_reader.GetString() is not { Length: > 0 } after)
                        {
                            return Fail<IReadOnlyList<LiveRowMove>>($"The move target of row '{id}' must be a string or null.");
                        }
                        afterId = after;
                    }
                    else if (_reader.TokenType != JsonTokenType.Null)
                    {
                        return Fail<IReadOnlyList<LiveRowMove>>($"The move target of row '{id}' must be a string or null.");
                    }
                    while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
                    {
                        _reader.Skip();
                    }
                }
                (items ??= []).Add(new LiveRowMove(id, afterId));
            }
            return items ?? (IReadOnlyList<LiveRowMove>)Array.Empty<LiveRowMove>();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? ReadAggregate(string queryName)
        {
            if (_reader.TokenType != JsonTokenType.StartArray)
            {
                return Fail<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>("The live query 'agg' member must be an array.");
            }
            var aggStart = checked((int)_reader.TokenStartIndex);
            if (LiveAggregateScanner.TryScanFlatAggregate(_span, aggStart, out var aggEnd, out var count, out var firstStart, out var firstEnd)
                && LiveAggregateScanner.EndsFrame(_span, aggEnd))
            {
                _finishedFrame = true;
                var fastSlice = _span.Slice(aggStart, aggEnd - aggStart);
                if (_reuseAggregate is not null && _reuseAggregate(queryName, fastSlice) is { } fastReused)
                {
                    return fastReused;
                }
                if (count == 0)
                {
                    return Array.Empty<IReadOnlyDictionary<string, JsonElement>>();
                }
                LiveAggregateScanner.Copy(fastSlice, out var fastBuf, out var fastOff);
                return new LiveAggregateRows(fastBuf, fastOff, fastSlice.Length, count, firstStart - aggStart, firstEnd - firstStart);
            }
            count = 0;
            firstStart = 0;
            firstEnd = 0;
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (_reader.TokenType != JsonTokenType.StartObject)
                {
                    return Fail<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>>("Each aggregate row must be an object.");
                }
                if (count == 0)
                {
                    firstStart = checked((int)_reader.TokenStartIndex);
                    _reader.Skip();
                    firstEnd = checked((int)_reader.BytesConsumed);
                }
                else
                {
                    _reader.Skip();
                }
                count++;
            }
            aggEnd = checked((int)_reader.BytesConsumed);
            var rawSlice = _span.Slice(aggStart, aggEnd - aggStart);
            if (_reuseAggregate is not null && _reuseAggregate(queryName, rawSlice) is { } reused)
            {
                return reused;
            }
            if (count == 0)
            {
                return Array.Empty<IReadOnlyDictionary<string, JsonElement>>();
            }
            LiveAggregateScanner.Copy(rawSlice, out var buf, out var off);
            return new LiveAggregateRows(buf, off, rawSlice.Length, count, firstStart - aggStart, firstEnd - firstStart);
        }

        private T? Fail<T>(string message)
            where T : class
        {
            Error ??= message;
            return null;
        }
    }
}
