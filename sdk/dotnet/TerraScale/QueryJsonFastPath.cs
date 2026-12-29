using System.Buffers.Text;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TerraScale;

internal ref struct RawJsonBuilder
{
    private const int InitialBytes = 1024;

    private const int MaxRetainedBytes = 64 * 1024;

    private const int MaxStringLength = 166_666_666;

    private const int DefaultWriterMaxDepth = 1000;

    private const int DefaultSerializerMaxDepth = 64;

    [ThreadStatic]
    private static byte[]? t_buffer;

    private static ReadOnlySpan<byte> PlainAscii =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 1, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 1, 0, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 1, 1, 1,
        0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0,
    ];

    private static ReadOnlySpan<byte> TwoDigits =>
        "00010203040506070809101112131415161718192021222324252627282930313233343536373839404142434445464748495051525354555657585960616263646566676869707172737475767778798081828384858687888990919293949596979899"u8;

    private static readonly int s_serializerMaxDepth = SdkWireJsonContext.Default.Options.MaxDepth is var configured and > 0
        ? configured
        : DefaultSerializerMaxDepth;

    private byte[] _buffer;
    private int _length;
    private readonly int _writerMaxDepth;
    private readonly int _serializerMaxDepth;

    private RawJsonBuilder(byte[] buffer, int writerMaxDepth)
    {
        _buffer = buffer;
        _length = 0;
        _writerMaxDepth = writerMaxDepth;
        _serializerMaxDepth = s_serializerMaxDepth;
    }

    public readonly ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryRent(Utf8JsonWriter writer, out RawJsonBuilder builder)
    {
        var writerOptions = writer.Options;
        if (writerOptions.Indented || !IsKnownEncoder(writerOptions.Encoder))
        {
            builder = default;
            return false;
        }
        var buffer = t_buffer;
        if (buffer is not null)
        {
            t_buffer = null;
        }
        else
        {
            buffer = new byte[InitialBytes];
        }
        builder = new RawJsonBuilder(buffer, writerOptions.MaxDepth == 0 ? DefaultWriterMaxDepth : writerOptions.MaxDepth);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void Return()
    {
        if (_buffer is not null && _buffer.Length <= MaxRetainedBytes)
        {
            t_buffer = _buffer;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool CanOpen(int depth) => depth < _writerMaxDepth;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool CanSerialize(int depth) => depth < _serializerMaxDepth;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Byte(byte value)
    {
        Ensure(1);
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buffer), _length++) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Bytes(ReadOnlySpan<byte> value)
    {
        var len = value.Length;
        Ensure(len);
        value.CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buffer), _length), len));
        _length += len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool String(string value)
    {
        var len = value.Length;
        if (len > MaxStringLength)
        {
            return false;
        }
        Ensure(len + 2);
        ref var dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buffer), _length);
        dst = (byte)'"';
        ref var src = ref MemoryMarshal.GetReference(value.AsSpan());
        ref var table = ref MemoryMarshal.GetReference(PlainAscii);
        for (var i = 0; i < len; i++)
        {
            var c = Unsafe.Add(ref src, i);
            if (c >= 128 || Unsafe.Add(ref table, c) == 0)
            {
                return false;
            }
            Unsafe.Add(ref dst, i + 1) = (byte)c;
        }
        Unsafe.Add(ref dst, len + 1) = (byte)'"';
        _length += len + 2;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Number(long value)
    {
        Ensure(20);
        ref var dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buffer), _length);
        var u = (ulong)value;
        if (u < 10)
        {
            dst = (byte)('0' + (int)u);
            _length++;
            return;
        }
        if (u < 100)
        {
            ref var pair = ref Unsafe.Add(ref MemoryMarshal.GetReference(TwoDigits), (int)u * 2);
            Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<ushort>(ref pair));
            _length += 2;
            return;
        }
        if (u < 1000)
        {
            var v = (int)u;
            var hi = v / 100;
            var lo = (v - (hi * 100)) * 2;
            dst = (byte)('0' + hi);
            ref var pair = ref Unsafe.Add(ref MemoryMarshal.GetReference(TwoDigits), lo);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 1), Unsafe.ReadUnaligned<ushort>(ref pair));
            _length += 3;
            return;
        }
        Utf8Formatter.TryFormat(value, _buffer.AsSpan(_length), out var written);
        _length += written;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Boolean(bool value)
    {
        if (BitConverter.IsLittleEndian)
        {
            Ensure(5);
            ref var dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buffer), _length);
            if (value)
            {
                Unsafe.WriteUnaligned(ref dst, 0x65757274U);
                _length += 4;
            }
            else
            {
                Unsafe.WriteUnaligned(ref dst, 0x736C6166U);
                Unsafe.Add(ref dst, 4) = (byte)'e';
                _length += 5;
            }
            return;
        }
        Bytes(value ? "true"u8 : "false"u8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Null()
    {
        if (BitConverter.IsLittleEndian)
        {
            Ensure(4);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buffer), _length), 0x6C6C756EU);
            _length += 4;
            return;
        }
        Bytes("null"u8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsKnownEncoder(JavaScriptEncoder? encoder) =>
        encoder is null || ReferenceEquals(encoder, JavaScriptEncoder.Default) || ReferenceEquals(encoder, JavaScriptEncoder.UnsafeRelaxedJsonEscaping);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Ensure(int count)
    {
        if (_buffer.Length - _length >= count)
        {
            return;
        }
        Grow(count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int count)
    {
        var next = new byte[Math.Max(_buffer.Length * 2, _length + count)];
        _buffer.AsSpan(0, _length).CopyTo(next);
        _buffer = next;
    }
}

internal static class QueryJsonFastPath
{
    private const int NoProperty = -1;

    private static readonly JsonEncodedText[] s_firstNames =
    [
        JsonEncodedText.Encode("where"),
        JsonEncodedText.Encode("sort"),
        JsonEncodedText.Encode("include"),
        JsonEncodedText.Encode("select"),
        JsonEncodedText.Encode("limit"),
    ];

    private static readonly Assembly s_sdkAssembly = typeof(QueryJsonFastPath).Assembly;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryWrite(Utf8JsonWriter writer, QueryRequest value)
    {
        if (!RawJsonBuilder.TryRent(writer, out var builder))
        {
            return false;
        }
        try
        {
            var first = Request(ref builder, value, writer.CurrentDepth);
            if (first == NoProperty)
            {
                return false;
            }
            writer.WriteStartObject();
            writer.WritePropertyName(s_firstNames[first]);
            writer.WriteRawValue(builder.Written, skipInputValidation: true);
            writer.WriteEndObject();
            return true;
        }
        finally
        {
            builder.Return();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Request(ref RawJsonBuilder b, QueryRequest value, int depth)
    {
        if (!b.CanOpen(depth))
        {
            return NoProperty;
        }
        var inner = depth + 1;
        var first = NoProperty;
        if (value.Computed is { Count: > 0 })
        {
            return NoProperty;
        }
        if (value.Where is { } where)
        {
            first = 0;
            if (!Node(ref b, where, inner))
            {
                return NoProperty;
            }
        }
        if (value.Sort is { } sort)
        {
            first = Property(ref b, first, 1, ",\"sort\":"u8);
            if (!WriteList<SortSpec, SortWriter>(ref b, sort, inner))
            {
                return NoProperty;
            }
        }
        if (value.Include is { } include)
        {
            first = Property(ref b, first, 2, ",\"include\":"u8);
            if (!WriteList<IncludeSpec, IncludeWriter>(ref b, include, inner))
            {
                return NoProperty;
            }
        }
        if (value.Select is { } select)
        {
            first = Property(ref b, first, 3, ",\"select\":"u8);
            if (!WriteList<string, StringWriter>(ref b, select, inner))
            {
                return NoProperty;
            }
        }
        first = Property(ref b, first, 4, ",\"limit\":"u8);
        b.Number(value.Limit);
        b.Bytes(",\"offset\":"u8);
        b.Number(value.Offset);
        if (value.Cursor is { } cursor)
        {
            b.Bytes(",\"cursor\":"u8);
            if (!b.String(cursor))
            {
                return NoProperty;
            }
        }
        if (value.IncludeTotal is { } includeTotal)
        {
            if (!b.CanSerialize(inner))
            {
                return NoProperty;
            }
            b.Bytes(",\"includeTotal\":"u8);
            b.Boolean(includeTotal);
        }
        return first;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Property(ref RawJsonBuilder b, int first, int index, ReadOnlySpan<byte> separatedName)
    {
        if (first == NoProperty)
        {
            return index;
        }
        b.Bytes(separatedName);
        return first;
    }

    private interface IItemWriter<in T>
    {
        bool Write(ref RawJsonBuilder b, T item, int depth);
    }

    private readonly struct NodeWriter : IItemWriter<FilterNode>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Write(ref RawJsonBuilder b, FilterNode item, int depth) => Node(ref b, item, depth);
    }

    private readonly struct SortWriter : IItemWriter<SortSpec>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Write(ref RawJsonBuilder b, SortSpec item, int depth) => Sort(ref b, item, depth);
    }

    private readonly struct IncludeWriter : IItemWriter<IncludeSpec>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Write(ref RawJsonBuilder b, IncludeSpec item, int depth) => Include(ref b, item, depth);
    }

    private readonly struct StringWriter : IItemWriter<string>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Write(ref RawJsonBuilder b, string item, int depth) => b.String(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WriteList<T, TWriter>(ref RawJsonBuilder b, IReadOnlyList<T> items, int depth)
        where T : class
        where TWriter : struct, IItemWriter<T>
    {
        if (!b.CanOpen(depth))
        {
            return false;
        }
        b.Byte((byte)'[');
        var inner = depth + 1;
        var ok = items switch
        {
            T[] array => WriteDense<T, TWriter>(ref b, array, inner),
            List<T> list when list.GetType() == typeof(List<T>) => WriteDense<T, TWriter>(ref b, CollectionsMarshal.AsSpan(list), inner),
            _ => IsSdkList(items) && WriteSequence<T, TWriter>(ref b, items, inner),
        };
        if (!ok)
        {
            return false;
        }
        b.Byte((byte)']');
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WriteDense<T, TWriter>(ref RawJsonBuilder b, ReadOnlySpan<T> items, int depth)
        where T : class
        where TWriter : struct, IItemWriter<T>
    {
        TWriter writer = default;
        for (var i = 0; i < items.Length; i++)
        {
            if (i > 0)
            {
                b.Byte((byte)',');
            }
            var item = items[i];
            if (item is null)
            {
                b.Null();
            }
            else if (!writer.Write(ref b, item, depth))
            {
                return false;
            }
        }
        return true;
    }

    private static bool WriteSequence<T, TWriter>(ref RawJsonBuilder b, IReadOnlyList<T> items, int depth)
        where T : class
        where TWriter : struct, IItemWriter<T>
    {
        TWriter writer = default;
        var count = items.Count;
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                b.Byte((byte)',');
            }
            var item = items[i];
            if (item is null)
            {
                b.Null();
            }
            else if (!writer.Write(ref b, item, depth))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsSdkList<T>(IReadOnlyList<T> items)
    {
        var type = items.GetType();
        if (ReferenceEquals(type, SdkListTypes<T>.First) || ReferenceEquals(type, SdkListTypes<T>.Second))
        {
            return true;
        }
        if (type.Assembly != s_sdkAssembly)
        {
            return false;
        }
        if (SdkListTypes<T>.First is null)
        {
            SdkListTypes<T>.First = type;
        }
        else
        {
            SdkListTypes<T>.Second = type;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool Node(ref RawJsonBuilder b, FilterNode node, int depth)
    {
        var inner = depth + 1;
        if (!b.CanOpen(depth) || !b.CanSerialize(inner) || (uint)node.Op > (uint)FilterOperator.IsEmpty || node.Args is not null)
        {
            return false;
        }
        b.Bytes(OperatorPrefix(node.Op));
        if (node.Field is { } field)
        {
            b.Bytes(",\"field\":"u8);
            if (!b.String(field))
            {
                return false;
            }
        }
        if (node.Fields is { } fields)
        {
            b.Bytes(",\"fields\":"u8);
            if (!WriteList<string, StringWriter>(ref b, fields, inner))
            {
                return false;
            }
        }
        if (node.Value is { } value)
        {
            b.Bytes(",\"value\":"u8);
            if (!value.TryWriteRaw(ref b))
            {
                return false;
            }
        }
        if (node.Children is { } children)
        {
            b.Bytes(",\"children\":"u8);
            if (!WriteList<FilterNode, NodeWriter>(ref b, children, inner))
            {
                return false;
            }
        }
        if (node.RelationName is { } relationName)
        {
            b.Bytes(",\"relationName\":"u8);
            if (!b.String(relationName))
            {
                return false;
            }
        }
        if (node.RelationFilter is { } relationFilter)
        {
            b.Bytes(",\"relationFilter\":"u8);
            if (!Node(ref b, relationFilter, inner))
            {
                return false;
            }
        }
        b.Byte((byte)'}');
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Sort(ref RawJsonBuilder b, SortSpec spec, int depth)
    {
        if (!b.CanOpen(depth) || !b.CanSerialize(depth + 1) || spec.Direction is not (SortDirection.Asc or SortDirection.Desc) || spec.Expr is not null)
        {
            return false;
        }
        if (spec.Field is { } field)
        {
            b.Bytes("{\"field\":"u8);
            if (!b.String(field))
            {
                return false;
            }
            b.Bytes(spec.Direction == SortDirection.Asc ? ",\"direction\":\"Asc\"}"u8 : ",\"direction\":\"Desc\"}"u8);
        }
        else
        {
            b.Bytes(spec.Direction == SortDirection.Asc ? "{\"direction\":\"Asc\"}"u8 : "{\"direction\":\"Desc\"}"u8);
        }
        return true;
    }

    private static bool Include(ref RawJsonBuilder b, IncludeSpec spec, int depth)
    {
        if (!b.CanOpen(depth))
        {
            return false;
        }
        var inner = depth + 1;
        b.Byte((byte)'{');
        var comma = false;
        if (spec.Relation is { } relation)
        {
            b.Bytes("\"relation\":"u8);
            if (!b.String(relation))
            {
                return false;
            }
            comma = true;
        }
        if (spec.As is { } alias)
        {
            b.Bytes(comma ? ",\"as\":"u8 : "\"as\":"u8);
            if (!b.String(alias))
            {
                return false;
            }
            comma = true;
        }
        if (spec.Where is { } where)
        {
            b.Bytes(comma ? ",\"where\":"u8 : "\"where\":"u8);
            if (!Node(ref b, where, inner))
            {
                return false;
            }
            comma = true;
        }
        if (spec.Sort is { } sort)
        {
            b.Bytes(comma ? ",\"sort\":"u8 : "\"sort\":"u8);
            if (!WriteList<SortSpec, SortWriter>(ref b, sort, inner))
            {
                return false;
            }
            comma = true;
        }
        if (spec.Limit is { } limit)
        {
            if (!b.CanSerialize(inner))
            {
                return false;
            }
            b.Bytes(comma ? ",\"limit\":"u8 : "\"limit\":"u8);
            b.Number(limit);
            comma = true;
        }
        if (spec.Include is { } nested)
        {
            b.Bytes(comma ? ",\"include\":"u8 : "\"include\":"u8);
            if (!WriteList<IncludeSpec, IncludeWriter>(ref b, nested, inner))
            {
                return false;
            }
        }
        b.Byte((byte)'}');
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> OperatorPrefix(FilterOperator op) => op switch
    {
        FilterOperator.Eq => "{\"op\":\"Eq\""u8,
        FilterOperator.Neq => "{\"op\":\"Neq\""u8,
        FilterOperator.Gt => "{\"op\":\"Gt\""u8,
        FilterOperator.Gte => "{\"op\":\"Gte\""u8,
        FilterOperator.Lt => "{\"op\":\"Lt\""u8,
        FilterOperator.Lte => "{\"op\":\"Lte\""u8,
        FilterOperator.In => "{\"op\":\"In\""u8,
        FilterOperator.Contains => "{\"op\":\"Contains\""u8,
        FilterOperator.StartsWith => "{\"op\":\"StartsWith\""u8,
        FilterOperator.EndsWith => "{\"op\":\"EndsWith\""u8,
        FilterOperator.IsNull => "{\"op\":\"IsNull\""u8,
        FilterOperator.And => "{\"op\":\"And\""u8,
        FilterOperator.Or => "{\"op\":\"Or\""u8,
        FilterOperator.Not => "{\"op\":\"Not\""u8,
        FilterOperator.Relation => "{\"op\":\"Relation\""u8,
        FilterOperator.NotIn => "{\"op\":\"NotIn\""u8,
        FilterOperator.IContains => "{\"op\":\"IContains\""u8,
        FilterOperator.ArrayContains => "{\"op\":\"ArrayContains\""u8,
        FilterOperator.Exists => "{\"op\":\"Exists\""u8,
        FilterOperator.Between => "{\"op\":\"Between\""u8,
        FilterOperator.IsEmpty => "{\"op\":\"IsEmpty\""u8,
        _ => throw new UnreachableException(),
    };
}

internal static class SdkListTypes<T>
{
    public static Type? First;

    public static Type? Second;
}
