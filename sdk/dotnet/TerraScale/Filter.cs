using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

internal enum FilterValueKind : byte
{
    Null,
    Text,
    Whole,
    Real,
    ShortReal,
    Exact,
    Flag,
    Instant,
    Identifier,
    Element,
    List,
}

[JsonConverter(typeof(FilterValueJsonConverter))]
public readonly struct FilterValue : IEquatable<FilterValue>
{
    private static readonly JsonElement s_nullElement = JsonElement.Parse("null");

    private readonly object? _reference;
    private readonly Int128 _bits;
    private readonly FilterValueKind _kind;

    public FilterValue(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            _kind = FilterValueKind.Null;
            return;
        }
        _kind = FilterValueKind.Element;
        _reference = element;
    }

    private FilterValue(FilterValueKind kind, Int128 bits, object? reference)
    {
        _kind = kind;
        _bits = bits;
        _reference = reference;
    }

    public static FilterValue Null => default;

    public JsonElement Element => _kind switch
    {
        FilterValueKind.Null => s_nullElement,
        FilterValueKind.Element => (JsonElement)_reference!,
        FilterValueKind.Text
            or FilterValueKind.Whole
            or FilterValueKind.Real
            or FilterValueKind.ShortReal
            or FilterValueKind.Exact
            or FilterValueKind.Flag
            or FilterValueKind.Instant
            or FilterValueKind.Identifier
            or FilterValueKind.List => Materialize(),
        _ => throw new InvalidOperationException("Unknown filter value kind."),
    };

    public JsonValueKind ValueKind => _kind switch
    {
        FilterValueKind.Null => JsonValueKind.Null,
        FilterValueKind.Text or FilterValueKind.Instant or FilterValueKind.Identifier => JsonValueKind.String,
        FilterValueKind.Whole or FilterValueKind.Real or FilterValueKind.ShortReal or FilterValueKind.Exact => JsonValueKind.Number,
        FilterValueKind.Flag => _bits != 0 ? JsonValueKind.True : JsonValueKind.False,
        FilterValueKind.Element => ((JsonElement)_reference!).ValueKind,
        FilterValueKind.List => JsonValueKind.Array,
        _ => throw new InvalidOperationException("Unknown filter value kind."),
    };

    public bool IsNull => _kind == FilterValueKind.Null;

    public static FilterValue FromArray(params ReadOnlySpan<FilterValue> values) =>
        new(FilterValueKind.List, 0, values.ToArray());

    public static implicit operator FilterValue(string? value) =>
        value is null ? default : new(FilterValueKind.Text, 0, value);

    public static implicit operator FilterValue(int value) => new(FilterValueKind.Whole, value, null);

    public static implicit operator FilterValue(long value) => new(FilterValueKind.Whole, value, null);

    public static implicit operator FilterValue(float value) =>
        new(FilterValueKind.ShortReal, BitConverter.SingleToInt32Bits(value), null);

    public static implicit operator FilterValue(double value) =>
        new(FilterValueKind.Real, BitConverter.DoubleToInt64Bits(value), null);

    public static implicit operator FilterValue(decimal value) =>
        new(FilterValueKind.Exact, Unsafe.BitCast<decimal, Int128>(value), null);

    public static implicit operator FilterValue(bool value) => new(FilterValueKind.Flag, value ? 1 : 0, null);

    public static implicit operator FilterValue(DateTimeOffset value) =>
        new(FilterValueKind.Instant, new Int128((ulong)(long)value.Offset.TotalMinutes, (ulong)value.Ticks), null);

    public static implicit operator FilterValue(DateTime value) =>
        new DateTimeOffset(
            value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            },
            TimeSpan.Zero);

    public static implicit operator FilterValue(Guid value) =>
        new(FilterValueKind.Identifier, Unsafe.BitCast<Guid, Int128>(value), null);

    public static implicit operator FilterValue(JsonElement value) => new(value);

    public static bool operator ==(FilterValue left, FilterValue right) => left.Equals(right);

    public static bool operator !=(FilterValue left, FilterValue right) => !left.Equals(right);

    public void WriteTo(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        switch (_kind)
        {
            case FilterValueKind.Null:
                writer.WriteNullValue();
                break;
            case FilterValueKind.Text:
                writer.WriteStringValue((string)_reference!);
                break;
            case FilterValueKind.Whole:
                writer.WriteNumberValue((long)_bits);
                break;
            case FilterValueKind.Real:
                writer.WriteNumberValue(BitConverter.Int64BitsToDouble((long)_bits));
                break;
            case FilterValueKind.ShortReal:
                writer.WriteNumberValue(BitConverter.Int32BitsToSingle((int)_bits));
                break;
            case FilterValueKind.Exact:
                writer.WriteNumberValue(Unsafe.BitCast<Int128, decimal>(_bits));
                break;
            case FilterValueKind.Flag:
                writer.WriteBooleanValue(_bits != 0);
                break;
            case FilterValueKind.Instant:
                writer.WriteStringValue(AsInstant());
                break;
            case FilterValueKind.Identifier:
                writer.WriteStringValue(Unsafe.BitCast<Int128, Guid>(_bits));
                break;
            case FilterValueKind.Element:
                ((JsonElement)_reference!).WriteTo(writer);
                break;
            case FilterValueKind.List:
                writer.WriteStartArray();
                foreach (var item in (FilterValue[])_reference!)
                {
                    item.WriteTo(writer);
                }
                writer.WriteEndArray();
                break;
            default:
                throw new InvalidOperationException("Unknown filter value kind.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryWriteRaw(ref RawJsonBuilder builder)
    {
        switch (_kind)
        {
            case FilterValueKind.Null:
                builder.Null();
                return true;
            case FilterValueKind.Text:
                return builder.String((string)_reference!);
            case FilterValueKind.Whole:
                builder.Number((long)_bits);
                return true;
            case FilterValueKind.Flag:
                builder.Boolean(_bits != 0);
                return true;
            case FilterValueKind.Real:
            case FilterValueKind.ShortReal:
            case FilterValueKind.Exact:
            case FilterValueKind.Instant:
            case FilterValueKind.Identifier:
            case FilterValueKind.Element:
            case FilterValueKind.List:
            default:
                return false;
        }
    }

    public bool Equals(FilterValue other)
    {
        if (_kind != other._kind)
        {
            return false;
        }
        return _kind switch
        {
            FilterValueKind.Null => true,
            FilterValueKind.Text => string.Equals((string)_reference!, (string)other._reference!, StringComparison.Ordinal),
            FilterValueKind.Element => JsonElement.DeepEquals((JsonElement)_reference!, (JsonElement)other._reference!),
            FilterValueKind.List => ((FilterValue[])_reference!).AsSpan().SequenceEqual((FilterValue[])other._reference!),
            FilterValueKind.Whole
                or FilterValueKind.Real
                or FilterValueKind.ShortReal
                or FilterValueKind.Exact
                or FilterValueKind.Flag
                or FilterValueKind.Instant
                or FilterValueKind.Identifier => _bits == other._bits,
            _ => false,
        };
    }

    public override bool Equals(object? obj) => obj is FilterValue other && Equals(other);

    public override int GetHashCode() => _kind switch
    {
        FilterValueKind.Null => 0,
        FilterValueKind.Text => HashCode.Combine(_kind, StringComparer.Ordinal.GetHashCode((string)_reference!)),
        FilterValueKind.Element => HashCode.Combine(_kind, ((JsonElement)_reference!).ValueKind),
        FilterValueKind.List => HashCode.Combine(_kind, ((FilterValue[])_reference!).Length),
        FilterValueKind.Whole
            or FilterValueKind.Real
            or FilterValueKind.ShortReal
            or FilterValueKind.Exact
            or FilterValueKind.Flag
            or FilterValueKind.Instant
            or FilterValueKind.Identifier => HashCode.Combine(_kind, _bits),
        _ => (int)_kind,
    };

    public override string ToString()
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private DateTimeOffset AsInstant() =>
        new((long)_bits, TimeSpan.FromMinutes((long)(_bits >> 64)));

    private JsonElement Materialize()
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteTo(writer);
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

public sealed class FilterValueJsonConverter : JsonConverter<FilterValue>
{
    public override bool HandleNull => true;

    public override FilterValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(JsonElement.ParseValue(ref reader));

    public override void Write(Utf8JsonWriter writer, FilterValue value, JsonSerializerOptions options) => value.WriteTo(writer);
}

public static class Filter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode Eq(string field, FilterValue value) => Compare(FilterOperator.Eq, field, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode Neq(string field, FilterValue value) => Compare(FilterOperator.Neq, field, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode Gt(string field, FilterValue value) => Compare(FilterOperator.Gt, field, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode Gte(string field, FilterValue value) => Compare(FilterOperator.Gte, field, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode Lt(string field, FilterValue value) => Compare(FilterOperator.Lt, field, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode Lte(string field, FilterValue value) => Compare(FilterOperator.Lte, field, value);

    public static FilterNode Contains(string field, string text) => Compare(FilterOperator.Contains, field, text);

    public static FilterNode StartsWith(string field, string text) => Compare(FilterOperator.StartsWith, field, text);

    public static FilterNode EndsWith(string field, string text) => Compare(FilterOperator.EndsWith, field, text);

    public static FilterNode In(string field, params ReadOnlySpan<FilterValue> values)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.In, field, FilterValue.FromArray(values));
    }

    public static FilterNode NotIn(string field, params ReadOnlySpan<FilterValue> values)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.NotIn, field, FilterValue.FromArray(values));
    }

    public static FilterNode InGroups(IReadOnlyList<string> fields, params ReadOnlySpan<FilterValue[]> groups) =>
        Groups(FilterOperator.In, fields, groups);

    public static FilterNode NotInGroups(IReadOnlyList<string> fields, params ReadOnlySpan<FilterValue[]> groups) =>
        Groups(FilterOperator.NotIn, fields, groups);

    public static FilterNode IContains(string field, string text) => Compare(FilterOperator.IContains, field, text);

    public static FilterNode ArrayContains(string field, FilterValue value) => Compare(FilterOperator.ArrayContains, field, value);

    public static FilterNode Exists(string field, bool exists = true) => Compare(FilterOperator.Exists, field, exists);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode IsNull(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.IsNull, field);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FilterNode IsNotNull(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.IsNull, field, (FilterValue)false);
    }

    public static FilterNode Between(string field, FilterValue low, FilterValue high)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.Between, field, FilterValue.FromArray(low, high));
    }

    public static FilterNode Between(ExprNode value, ExprNode low, ExprNode high) =>
        Op(FilterOperator.Between, value, low, high);

    public static FilterNode IsEmpty(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(FilterOperator.IsEmpty, field);
    }

    public static FilterNode IsEmpty(ExprNode value) => Op(FilterOperator.IsEmpty, value);

    public static FilterNode IsJsonNull(string field) => IsJsonNull(Expr.Field(field));

    public static FilterNode IsJsonNull(ExprNode value) =>
        Compare(FilterOperator.Eq, Expr.TypeOf(value), Expr.Value("null"));

    public static FilterNode IsMissing(string field) => IsMissing(Expr.Field(field));

    public static FilterNode IsMissing(ExprNode value) =>
        Compare(FilterOperator.Eq, Expr.TypeOf(value), Expr.Value("missing"));

    public static FilterNode Compare(FilterOperator op, ExprNode left, ExprNode right) => Op(op, left, right);

    public static FilterNode CompareFields(FilterOperator op, string left, string right) =>
        Op(op, Expr.Field(left), Expr.Field(right));

    public static FilterNode Op(FilterOperator op, params ReadOnlySpan<ExprNode> args)
    {
        if (op == FilterOperator.Relation)
        {
            throw new ArgumentException("Relation filters take a relation name, not expression arguments.", nameof(op));
        }
        if (args.IsEmpty)
        {
            throw new ArgumentException("At least one expression argument is required.", nameof(args));
        }
        foreach (var arg in args)
        {
            ArgumentNullException.ThrowIfNull(arg, nameof(args));
        }
        return new FilterNode(op) { Args = args.ToArray() };
    }

    private static FilterNode Groups(FilterOperator op, IReadOnlyList<string> fields, ReadOnlySpan<FilterValue[]> groups)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0)
        {
            throw new ArgumentException("At least one field is required.", nameof(fields));
        }
        foreach (var field in fields)
        {
            ArgumentException.ThrowIfNullOrEmpty(field);
        }
        var tuples = new FilterValue[groups.Length];
        for (var i = 0; i < groups.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(groups[i]);
            if (groups[i].Length != fields.Count)
            {
                throw new ArgumentException("Each group needs one value per field.", nameof(groups));
            }
            tuples[i] = FilterValue.FromArray(groups[i]);
        }
        return new FilterNode(op, Value: FilterValue.FromArray(tuples)) { Fields = [.. fields] };
    }

    public static FilterNode And(params ReadOnlySpan<FilterNode> filters) => Group(FilterOperator.And, filters);

    public static FilterNode Or(params ReadOnlySpan<FilterNode> filters) => Group(FilterOperator.Or, filters);

    public static FilterNode Not(FilterNode filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return new FilterNode(FilterOperator.Not, Children: [filter]);
    }

    public static FilterNode Relation(string relation, FilterNode? filter = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(relation);
        return new FilterNode(FilterOperator.Relation, RelationName: relation, RelationFilter: filter);
    }

    internal static FilterNode Combine(FilterOperator op, FilterNode? current, FilterNode next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (current is null)
        {
            return next;
        }
        return current.Op == op && current.Children is { } children
            ? current with { Children = [.. children, next] }
            : new FilterNode(op, Children: [current, next]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static FilterNode Compare(FilterOperator op, string field, FilterValue value)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return new FilterNode(op, field, value);
    }

    private static FilterNode Group(FilterOperator op, ReadOnlySpan<FilterNode> filters)
    {
        foreach (var filter in filters)
        {
            ArgumentNullException.ThrowIfNull(filter);
        }
        return new FilterNode(op, Children: [.. filters]);
    }
}
