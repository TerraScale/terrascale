using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace TerraScale;

internal sealed class RawJsonBuilder
{
    private const int InitialBytes = 1024;

    private const int MaxRetainedBytes = 64 * 1024;

    private const int MaxStringLength = 166_666_666;

    private const int DefaultWriterMaxDepth = 1000;

    private const int DefaultSerializerMaxDepth = 64;

    [ThreadStatic]
    private static RawJsonBuilder? t_cached;

    private static readonly SearchValues<byte> s_plain = SearchValues.Create(
        " !#$%()*,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~"u8);

    private static readonly int s_serializerMaxDepth = SdkWireJsonContext.Default.Options.MaxDepth is var configured and > 0
        ? configured
        : DefaultSerializerMaxDepth;

    private byte[] _buffer = new byte[InitialBytes];
    private int _length;
    private int _writerMaxDepth;
    private int _serializerMaxDepth;

    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    public static RawJsonBuilder? Rent(Utf8JsonWriter writer)
    {
        var writerOptions = writer.Options;
        if (writerOptions.Indented || !IsKnownEncoder(writerOptions.Encoder))
        {
            return null;
        }
        var builder = t_cached ?? new RawJsonBuilder();
        t_cached = null;
        builder._length = 0;
        builder._writerMaxDepth = writerOptions.MaxDepth == 0 ? DefaultWriterMaxDepth : writerOptions.MaxDepth;
        builder._serializerMaxDepth = s_serializerMaxDepth;
        return builder;
    }

    public static void Return(RawJsonBuilder builder)
    {
        if (builder._buffer.Length <= MaxRetainedBytes)
        {
            t_cached = builder;
        }
    }

    public bool CanOpen(int depth) => depth < _writerMaxDepth;

    public bool CanSerialize(int depth) => depth < _serializerMaxDepth;

    public void Byte(byte value)
    {
        Ensure(1);
        _buffer[_length++] = value;
    }

    public void Bytes(ReadOnlySpan<byte> value)
    {
        Ensure(value.Length);
        value.CopyTo(_buffer.AsSpan(_length));
        _length += value.Length;
    }

    public bool String(string value)
    {
        if (value.Length > MaxStringLength)
        {
            return false;
        }
        Ensure((value.Length * 3) + 2);
        var start = _length + 1;
        if (Utf8.FromUtf16(value, _buffer.AsSpan(start), out _, out var written, replaceInvalidSequences: false) != OperationStatus.Done
            || _buffer.AsSpan(start, written).ContainsAnyExcept(s_plain))
        {
            return false;
        }
        _buffer[_length] = (byte)'"';
        _length = start + written;
        _buffer[_length++] = (byte)'"';
        return true;
    }

    public void Number(long value)
    {
        Ensure(20);
        Utf8Formatter.TryFormat(value, _buffer.AsSpan(_length), out var written);
        _length += written;
    }

    public void Boolean(bool value) => Bytes(value ? "true"u8 : "false"u8);

    public void Null() => Bytes("null"u8);

    private static bool IsKnownEncoder(JavaScriptEncoder? encoder) =>
        encoder is null || ReferenceEquals(encoder, JavaScriptEncoder.Default) || ReferenceEquals(encoder, JavaScriptEncoder.UnsafeRelaxedJsonEscaping);

    private void Ensure(int count)
    {
        if (_buffer.Length - _length >= count)
        {
            return;
        }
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

    private static readonly Func<RawJsonBuilder, FilterNode, int, bool> s_node = Node;

    private static readonly Func<RawJsonBuilder, SortSpec, int, bool> s_sort = Sort;

    private static readonly Func<RawJsonBuilder, IncludeSpec, int, bool> s_include = Include;

    private static readonly Func<RawJsonBuilder, string, int, bool> s_select = static (b, field, _) => b.String(field);

    private static readonly Assembly s_sdkAssembly = typeof(QueryJsonFastPath).Assembly;

    public static bool TryWrite(Utf8JsonWriter writer, QueryRequest value)
    {
        if (RawJsonBuilder.Rent(writer) is not { } builder)
        {
            return false;
        }
        try
        {
            var first = Request(builder, value, writer.CurrentDepth);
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
            RawJsonBuilder.Return(builder);
        }
    }

    private static int Request(RawJsonBuilder b, QueryRequest value, int depth)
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
            if (!Node(b, where, inner))
            {
                return NoProperty;
            }
        }
        if (value.Sort is { } sort)
        {
            first = Property(b, first, 1, ",\"sort\":"u8);
            if (!Items(b, sort, inner, s_sort))
            {
                return NoProperty;
            }
        }
        if (value.Include is { } include)
        {
            first = Property(b, first, 2, ",\"include\":"u8);
            if (!Items(b, include, inner, s_include))
            {
                return NoProperty;
            }
        }
        if (value.Select is { } select)
        {
            first = Property(b, first, 3, ",\"select\":"u8);
            if (!Items(b, select, inner, s_select))
            {
                return NoProperty;
            }
        }
        first = Property(b, first, 4, ",\"limit\":"u8);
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

    private static int Property(RawJsonBuilder b, int first, int index, ReadOnlySpan<byte> separatedName)
    {
        if (first == NoProperty)
        {
            return index;
        }
        b.Bytes(separatedName);
        return first;
    }

    private static bool Items<T>(RawJsonBuilder b, IReadOnlyList<T> items, int depth, Func<RawJsonBuilder, T, int, bool> write)
        where T : class
    {
        if (!b.CanOpen(depth))
        {
            return false;
        }
        b.Byte((byte)'[');
        var ok = items switch
        {
            T[] array => Dense(b, (ReadOnlySpan<T>)array, depth + 1, write),
            List<T> list when list.GetType() == typeof(List<T>) =>
                Dense(b, (ReadOnlySpan<T>)CollectionsMarshal.AsSpan(list), depth + 1, write),
            _ => IsSdkList(items) && Sequence(b, items, depth + 1, write),
        };
        if (!ok)
        {
            return false;
        }
        b.Byte((byte)']');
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

    private static bool Dense<T>(RawJsonBuilder b, ReadOnlySpan<T> items, int depth, Func<RawJsonBuilder, T, int, bool> write)
        where T : class
    {
        for (var i = 0; i < items.Length; i++)
        {
            if (!Item(b, items[i], i > 0, depth, write))
            {
                return false;
            }
        }
        return true;
    }

    private static bool Sequence<T>(RawJsonBuilder b, IReadOnlyList<T> items, int depth, Func<RawJsonBuilder, T, int, bool> write)
        where T : class
    {
        var count = items.Count;
        for (var i = 0; i < count; i++)
        {
            if (!Item(b, items[i], i > 0, depth, write))
            {
                return false;
            }
        }
        return true;
    }

    private static bool Item<T>(RawJsonBuilder b, T? item, bool comma, int depth, Func<RawJsonBuilder, T, int, bool> write)
        where T : class
    {
        if (comma)
        {
            b.Byte((byte)',');
        }
        if (item is null)
        {
            b.Null();
            return true;
        }
        return write(b, item, depth);
    }

    private static bool Node(RawJsonBuilder b, FilterNode node, int depth)
    {
        var inner = depth + 1;
        if (!b.CanOpen(depth) || !b.CanSerialize(inner) || (uint)node.Op > (uint)FilterOperator.IsEmpty || node.Args is not null)
        {
            return false;
        }
        b.Bytes("{\"op\":\""u8);
        b.Bytes(OperatorName(node.Op));
        b.Byte((byte)'"');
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
            if (!Items(b, fields, inner, s_select))
            {
                return false;
            }
        }
        if (node.Value is { } value)
        {
            b.Bytes(",\"value\":"u8);
            if (!value.TryWriteRaw(b))
            {
                return false;
            }
        }
        if (node.Children is { } children)
        {
            b.Bytes(",\"children\":"u8);
            if (!Items(b, children, inner, s_node))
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
            if (!Node(b, relationFilter, inner))
            {
                return false;
            }
        }
        b.Byte((byte)'}');
        return true;
    }

    private static bool Sort(RawJsonBuilder b, SortSpec spec, int depth)
    {
        if (!b.CanOpen(depth) || !b.CanSerialize(depth + 1) || spec.Direction is not (SortDirection.Asc or SortDirection.Desc) || spec.Expr is not null)
        {
            return false;
        }
        b.Byte((byte)'{');
        if (spec.Field is { } field)
        {
            b.Bytes("\"field\":"u8);
            if (!b.String(field))
            {
                return false;
            }
            b.Byte((byte)',');
        }
        b.Bytes(spec.Direction == SortDirection.Asc ? "\"direction\":\"Asc\"}"u8 : "\"direction\":\"Desc\"}"u8);
        return true;
    }

    private static bool Include(RawJsonBuilder b, IncludeSpec spec, int depth)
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
            if (!Node(b, where, inner))
            {
                return false;
            }
            comma = true;
        }
        if (spec.Sort is { } sort)
        {
            b.Bytes(comma ? ",\"sort\":"u8 : "\"sort\":"u8);
            if (!Items(b, sort, inner, s_sort))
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
            if (!Items(b, nested, inner, s_include))
            {
                return false;
            }
        }
        b.Byte((byte)'}');
        return true;
    }

    private static ReadOnlySpan<byte> OperatorName(FilterOperator op) => op switch
    {
        FilterOperator.Eq => "Eq"u8,
        FilterOperator.Neq => "Neq"u8,
        FilterOperator.Gt => "Gt"u8,
        FilterOperator.Gte => "Gte"u8,
        FilterOperator.Lt => "Lt"u8,
        FilterOperator.Lte => "Lte"u8,
        FilterOperator.In => "In"u8,
        FilterOperator.Contains => "Contains"u8,
        FilterOperator.StartsWith => "StartsWith"u8,
        FilterOperator.EndsWith => "EndsWith"u8,
        FilterOperator.IsNull => "IsNull"u8,
        FilterOperator.And => "And"u8,
        FilterOperator.Or => "Or"u8,
        FilterOperator.Not => "Not"u8,
        FilterOperator.Relation => "Relation"u8,
        FilterOperator.NotIn => "NotIn"u8,
        FilterOperator.IContains => "IContains"u8,
        FilterOperator.ArrayContains => "ArrayContains"u8,
        FilterOperator.Exists => "Exists"u8,
        FilterOperator.Between => "Between"u8,
        FilterOperator.IsEmpty => "IsEmpty"u8,
        _ => throw new UnreachableException(),
    };
}

internal static class SdkListTypes<T>
{
    public static Type? First;

    public static Type? Second;
}
