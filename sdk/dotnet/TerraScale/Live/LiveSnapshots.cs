using System.Buffers;
using System.Collections;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace TerraScale;

internal sealed class LiveSnapshotSignal
{
    private static readonly BoundedChannelOptions Options = new(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    };

    private readonly Lock _gate = new();
    private readonly List<Channel<bool>> _subscribers = [];
    private bool _completed;

    public void Notify()
    {
        lock (_gate)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(true);
            }
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryComplete();
            }
            _subscribers.Clear();
        }
    }

    public async IAsyncEnumerable<TResult> ReadAsync<TResult>(
        Func<TResult> current,
        Func<TResult, TResult, bool> unchanged,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TResult : class
    {
        var channel = Channel.CreateBounded<bool>(Options);
        channel.Writer.TryWrite(true);
        lock (_gate)
        {
            if (_completed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                _subscribers.Add(channel);
            }
        }
        try
        {
            TResult? last = null;
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out _))
                {
                }
                var snapshot = current();
                if (last is not null && (ReferenceEquals(snapshot, last) || unchanged(last, snapshot)))
                {
                    continue;
                }
                last = snapshot;
                yield return snapshot;
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(channel);
            }
            channel.Writer.TryComplete();
        }
    }
}

internal static class LiveSnapshotComparer
{
    public static bool Unchanged<TItem>(
        IReadOnlyList<TItem> previousItems,
        IReadOnlyList<TItem> currentItems,
        (long? Total, LiveStatus Status, LiveWatermark? Watermark, LiveError? Error) previous,
        (long? Total, LiveStatus Status, LiveWatermark? Watermark, LiveError? Error) current)
        where TItem : class
    {
        if (previous.Total != current.Total
            || previous.Status != current.Status
            || !Equals(previous.Error, current.Error)
            || !ReferenceEquals(previous.Watermark, current.Watermark)
            || previousItems.Count != currentItems.Count)
        {
            return false;
        }
        if (ReferenceEquals(previousItems, currentItems))
        {
            return true;
        }
        for (var index = 0; index < currentItems.Count; index++)
        {
            if (!ReferenceEquals(previousItems[index], currentItems[index]))
            {
                return false;
            }
        }
        return true;
    }
}


internal enum LivePatchPathKind : byte
{
    DataField,
    DataRoot,
    UpdatedAt,
    CreatedAt,
    Id,
    Custom,
}

internal readonly record struct LiveRawPatch(
    bool IsSet,
    LivePatchPathKind Kind,
    int FieldOffset,
    int FieldLength,
    string[]? Path,
    int ValueOffset,
    int ValueLength,
    JsonTokenType ValueToken);

internal sealed class LiveRawDocument
{
    private struct FieldEntry
    {
        public byte[] NameUtf8;
        public string? Name;
        public byte[] ValueBuffer;
        public int ValueLength;
    }

    private readonly string _id;
    private DateTimeOffset _createdAt;
    private DateTimeOffset _updatedAt;
    private byte[]? _wholeData;
    private FieldEntry[]? _fields;
    private int _fieldCount;
    private StoredDocument? _materialized;
    private bool _fieldsDirty;

    public LiveRawDocument(string id, DateTimeOffset createdAt, DateTimeOffset updatedAt, byte[]? wholeData)
    {
        _id = id;
        _createdAt = createdAt;
        _updatedAt = updatedAt;
        _wholeData = wholeData;
    }

    private LiveRawDocument(string id, DateTimeOffset createdAt, DateTimeOffset updatedAt, byte[]? wholeData, FieldEntry[]? fields, int fieldCount, bool fieldsDirty)
    {
        _id = id;
        _createdAt = createdAt;
        _updatedAt = updatedAt;
        _wholeData = wholeData;
        _fields = fields;
        _fieldCount = fieldCount;
        _fieldsDirty = fieldsDirty;
    }

    public string Id => _id;

    public DateTimeOffset CreatedAt => _createdAt;

    public DateTimeOffset UpdatedAt => _updatedAt;

    public LiveRawDocument Clone()
    {
        FieldEntry[]? fieldsCopy = null;
        if (_fields is { } src && _fieldCount > 0)
        {
            fieldsCopy = new FieldEntry[_fieldCount];
            for (var i = 0; i < _fieldCount; i++)
            {
                var valueCopy = src[i].ValueLength == 0 ? [] : src[i].ValueBuffer.AsSpan(0, src[i].ValueLength).ToArray();
                fieldsCopy[i] = new FieldEntry
                {
                    NameUtf8 = src[i].NameUtf8,
                    Name = src[i].Name,
                    ValueBuffer = valueCopy,
                    ValueLength = src[i].ValueLength,
                };
            }
        }
        return new LiveRawDocument(_id, _createdAt, _updatedAt, _wholeData, fieldsCopy, _fieldCount, _fieldsDirty);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool TryApply(ReadOnlySpan<byte> frameData, LiveRawPatch[] patches, out bool needsFallback)
    {
        needsFallback = false;
        for (var i = 0; i < patches.Length; i++)
        {
            if (patches[i].Kind == LivePatchPathKind.Custom)
            {
                needsFallback = true;
                return false;
            }
        }
        for (var i = 0; i < patches.Length; i++)
        {
            ref readonly var p = ref patches[i];
            var valueSpan = p.ValueLength > 0 ? frameData.Slice(p.ValueOffset, p.ValueLength) : ReadOnlySpan<byte>.Empty;
            switch (p.Kind)
            {
                case LivePatchPathKind.DataField:
                    EnsureFields();
                    var nameSpan = frameData.Slice(p.FieldOffset, p.FieldLength);
                    if (p.IsSet)
                    {
                        SetField(nameSpan, valueSpan);
                    }
                    else
                    {
                        RemoveField(nameSpan);
                    }
                    _fieldsDirty = true;
                    _wholeData = null;
                    _materialized = null;
                    break;
                case LivePatchPathKind.DataRoot:
                    _fields = null;
                    _fieldCount = 0;
                    _fieldsDirty = false;
                    if (p.IsSet)
                    {
                        if (p.ValueToken == JsonTokenType.StartObject)
                        {
                            _wholeData = valueSpan.ToArray();
                        }
                        else if (p.ValueToken == JsonTokenType.Null)
                        {
                            _wholeData = "{}"u8.ToArray();
                        }
                        else
                        {
                            return false;
                        }
                    }
                    else
                    {
                        _wholeData = "{}"u8.ToArray();
                    }
                    _materialized = null;
                    break;
                case LivePatchPathKind.UpdatedAt:
                    if (p.IsSet)
                    {
                        if (!TryReadDateTimeOffset(valueSpan, out _updatedAt))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        _updatedAt = default;
                    }
                    _materialized = null;
                    break;
                case LivePatchPathKind.CreatedAt:
                    if (p.IsSet)
                    {
                        if (!TryReadDateTimeOffset(valueSpan, out _createdAt))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        _createdAt = default;
                    }
                    _materialized = null;
                    break;
                case LivePatchPathKind.Id:
                    if (!p.IsSet)
                    {
                        return false;
                    }
                    var idReader = new Utf8JsonReader(valueSpan);
                    if (!idReader.Read() || idReader.TokenType != JsonTokenType.String || !idReader.ValueTextEquals(_id))
                    {
                        return false;
                    }
                    break;
            }
        }
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public byte[] GetOrBuildDataUtf8()
    {
        if (_wholeData is { } cached && !_fieldsDirty)
        {
            return cached;
        }
        var buffer = SdkBuffers.Rent();
        try
        {
            WriteDataUtf8(buffer);
            var copy = buffer.WrittenSpan.ToArray();
            _wholeData = copy;
            _fieldsDirty = false;
            return copy;
        }
        finally
        {
            SdkBuffers.Return(buffer);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void WriteDataUtf8(ArrayBufferWriter<byte> buffer)
    {
        if (_wholeData is { } whole && !_fieldsDirty)
        {
            var dst = buffer.GetSpan(whole.Length);
            whole.CopyTo(dst);
            buffer.Advance(whole.Length);
            return;
        }
        var fields = _fields;
        var count = _fieldCount;
        buffer.Write([(byte)'{']);
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                buffer.Write([(byte)',']);
            }
            ref readonly var entry = ref fields![i];
            var total = entry.NameUtf8.Length + entry.ValueLength + 3;
            var span = buffer.GetSpan(total);
            span[0] = (byte)'"';
            entry.NameUtf8.CopyTo(span[1..]);
            var pos = 1 + entry.NameUtf8.Length;
            span[pos++] = (byte)'"';
            span[pos++] = (byte)':';
            entry.ValueBuffer.AsSpan(0, entry.ValueLength).CopyTo(span[pos..]);
            buffer.Advance(pos + entry.ValueLength);
        }
        buffer.Write([(byte)'}']);
    }

    public StoredDocument ToStoredDocument()
    {
        if (_materialized is { } existing)
        {
            return existing;
        }
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var bytes = GetOrBuildDataUtf8();
        if (bytes.Length > 2)
        {
            var root = JsonElement.Parse(bytes);
            foreach (var property in root.EnumerateObject())
            {
                data[property.Name] = property.Value;
            }
        }
        return _materialized = new StoredDocument(_id, _createdAt, _updatedAt, data);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void EnsureFields()
    {
        if (_fields is not null)
        {
            return;
        }
        var bytes = _wholeData;
        if (bytes is null || bytes.Length <= 2)
        {
            _fields = new FieldEntry[8];
            _fieldCount = 0;
            return;
        }
        var entries = new FieldEntry[8];
        var count = 0;
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            _fields = entries;
            _fieldCount = 0;
            return;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                break;
            }
            var nameUtf8 = reader.ValueSpan.ToArray();
            if (!reader.Read())
            {
                break;
            }
            var valStart = checked((int)reader.TokenStartIndex);
            reader.Skip();
            var valEnd = checked((int)reader.BytesConsumed);
            var valLen = valEnd - valStart;
            if (count == entries.Length)
            {
                Array.Resize(ref entries, entries.Length * 2);
            }
            entries[count++] = new FieldEntry
            {
                NameUtf8 = nameUtf8,
                Name = null,
                ValueBuffer = bytes.AsSpan(valStart, valLen).ToArray(),
                ValueLength = valLen,
            };
        }
        _fields = entries;
        _fieldCount = count;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void SetField(ReadOnlySpan<byte> nameUtf8, ReadOnlySpan<byte> valueUtf8)
    {
        var fields = _fields!;
        var count = _fieldCount;
        for (var i = 0; i < count; i++)
        {
            if (fields[i].NameUtf8.AsSpan().SequenceEqual(nameUtf8))
            {
                if (fields[i].ValueBuffer.Length < valueUtf8.Length)
                {
                    fields[i].ValueBuffer = valueUtf8.ToArray();
                }
                else
                {
                    valueUtf8.CopyTo(fields[i].ValueBuffer);
                }
                fields[i].ValueLength = valueUtf8.Length;
                return;
            }
        }
        if (count == fields.Length)
        {
            Array.Resize(ref fields, Math.Max(fields.Length * 2, 8));
            _fields = fields;
        }
        fields[count] = new FieldEntry
        {
            NameUtf8 = nameUtf8.ToArray(),
            Name = null,
            ValueBuffer = valueUtf8.ToArray(),
            ValueLength = valueUtf8.Length,
        };
        _fieldCount = count + 1;
    }

    private void RemoveField(ReadOnlySpan<byte> nameUtf8)
    {
        var fields = _fields!;
        var count = _fieldCount;
        for (var i = 0; i < count; i++)
        {
            if (fields[i].NameUtf8.AsSpan().SequenceEqual(nameUtf8))
            {
                count--;
                for (var j = i; j < count; j++)
                {
                    fields[j] = fields[j + 1];
                }
                fields[count] = default;
                _fieldCount = count;
                return;
            }
        }
    }

    private static bool TryReadDateTimeOffset(ReadOnlySpan<byte> utf8, out DateTimeOffset value)
    {
        var reader = new Utf8JsonReader(utf8);
        if (reader.Read() && reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out value))
        {
            return true;
        }
        value = default;
        return false;
    }
}

internal sealed class LiveSingleNodeVector(string node, long seq) : IReadOnlyDictionary<string, long>
{
    public int Count => 1;

    public IEnumerable<string> Keys => [node];

    public IEnumerable<long> Values => [seq];

    public long this[string key] =>
        string.Equals(key, node, StringComparison.Ordinal) ? seq : throw new KeyNotFoundException();

    public bool ContainsKey(string key) => string.Equals(key, node, StringComparison.Ordinal);

    public bool TryGetValue(string key, out long value)
    {
        if (string.Equals(key, node, StringComparison.Ordinal))
        {
            value = seq;
            return true;
        }
        value = 0;
        return false;
    }

    public IEnumerator<KeyValuePair<string, long>> GetEnumerator()
    {
        yield return new KeyValuePair<string, long>(node, seq);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal static class LiveAggregateScanner
{
    private const int SlabBytes = 64 * 1024;

    [ThreadStatic]
    private static byte[]? t_slab;

    [ThreadStatic]
    private static int t_slabOffset;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<byte> source, out byte[] buffer, out int offset)
    {
        var len = source.Length;
        if (len > SlabBytes / 2)
        {
            buffer = GC.AllocateUninitializedArray<byte>(len);
            source.CopyTo(buffer);
            offset = 0;
            return;
        }
        var slab = t_slab;
        var pos = t_slabOffset;
        if (slab is null || pos + len > slab.Length)
        {
            slab = GC.AllocateUninitializedArray<byte>(SlabBytes);
            t_slab = slab;
            pos = 0;
        }
        source.CopyTo(slab.AsSpan(pos, len));
        t_slabOffset = pos + len;
        buffer = slab;
        offset = pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EndsFrame(ReadOnlySpan<byte> span, int pos)
    {
        var braces = 0;
        var len = span.Length;
        ref var p0 = ref MemoryMarshal.GetReference(span);
        while (pos < len)
        {
            var b = Unsafe.Add(ref p0, pos++);
            if (b == (byte)'}')
            {
                if (++braces > 3)
                {
                    return false;
                }
            }
            else if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }
        return braces == 3;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryScanFlatAggregate(
        ReadOnlySpan<byte> span,
        int start,
        out int end,
        out int count,
        out int firstStart,
        out int firstEnd)
    {
        end = 0;
        count = 0;
        firstStart = 0;
        firstEnd = 0;
        var len = span.Length;
        ref var p0 = ref MemoryMarshal.GetReference(span);
        var i = start + 1;
        if (i >= len)
        {
            return false;
        }
        while (i < len && Unsafe.Add(ref p0, i) <= (byte)' ')
        {
            if (Unsafe.Add(ref p0, i) is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
            i++;
        }
        if (i < len && Unsafe.Add(ref p0, i) == (byte)']')
        {
            end = i + 1;
            return true;
        }
        while (true)
        {
            if (i >= len || Unsafe.Add(ref p0, i) != (byte)'{')
            {
                return false;
            }
            var objStart = i++;
            var needComma = false;
            while (true)
            {
                if (i >= len)
                {
                    return false;
                }
                var ch = Unsafe.Add(ref p0, i);
                if (ch == (byte)'}')
                {
                    i++;
                    break;
                }
                if (needComma)
                {
                    if (ch != (byte)',' || ++i >= len)
                    {
                        return false;
                    }
                    ch = Unsafe.Add(ref p0, i);
                }
                if (ch != (byte)'"')
                {
                    return false;
                }
                i++;
                var closedKey = false;
                while (i < len)
                {
                    var b = Unsafe.Add(ref p0, i++);
                    if (b == (byte)'"')
                    {
                        closedKey = true;
                        break;
                    }
                    if ((uint)(b - 0x20) >= 0x60 || b == (byte)'\\')
                    {
                        return false;
                    }
                }
                if (!closedKey || i >= len || Unsafe.Add(ref p0, i++) != (byte)':' || i >= len)
                {
                    return false;
                }
                var vb = Unsafe.Add(ref p0, i);
                if (vb == (byte)'"')
                {
                    i++;
                    var closedVal = false;
                    while (i < len)
                    {
                        var b = Unsafe.Add(ref p0, i++);
                        if (b == (byte)'"')
                        {
                            closedVal = true;
                            break;
                        }
                        if ((uint)(b - 0x20) >= 0x60 || b == (byte)'\\')
                        {
                            return false;
                        }
                    }
                    if (!closedVal)
                    {
                        return false;
                    }
                }
                else if ((uint)(vb - (byte)'0') <= 9 || vb == (byte)'-')
                {
                    if (vb == (byte)'-' && (++i >= len || (uint)((vb = Unsafe.Add(ref p0, i)) - (byte)'0') > 9))
                    {
                        return false;
                    }
                    i++;
                    if (vb == (byte)'0')
                    {
                        if (i < len && (uint)(Unsafe.Add(ref p0, i) - (byte)'0') <= 9)
                        {
                            return false;
                        }
                    }
                    else
                    {
                        while (i < len && (uint)(Unsafe.Add(ref p0, i) - (byte)'0') <= 9)
                        {
                            i++;
                        }
                    }
                    if (i < len && Unsafe.Add(ref p0, i) is (byte)'.' or (byte)'e' or (byte)'E')
                    {
                        return false;
                    }
                }
                else if (vb == (byte)'t' && i + 4 <= len && span.Slice(i, 4).SequenceEqual("true"u8))
                {
                    i += 4;
                }
                else if (vb == (byte)'f' && i + 5 <= len && span.Slice(i, 5).SequenceEqual("false"u8))
                {
                    i += 5;
                }
                else if (vb == (byte)'n' && i + 4 <= len && span.Slice(i, 4).SequenceEqual("null"u8))
                {
                    i += 4;
                }
                else
                {
                    return false;
                }
                needComma = true;
            }
            if (count == 0)
            {
                firstStart = objStart;
                firstEnd = i;
            }
            count++;
            if (i >= len)
            {
                return false;
            }
            var sep = Unsafe.Add(ref p0, i++);
            if (sep == (byte)']')
            {
                end = i;
                return true;
            }
            if (sep != (byte)',')
            {
                return false;
            }
        }
    }
}

