using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal enum JsonTest
{
    Equal,
    NotEqual,
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual,
    Missing,
    Present,
    Exists,
    NotExists,
    In,
    NotIn,
    Contains,
    StartsWith,
    EndsWith,
    ContainsIgnoreCase,
    ArrayContains,
}

[Flags]
internal enum JsonLiterals
{
    None = 0,
    True = 1,
    False = 2,
    Null = 4,
}

internal static unsafe class JsonFilter
{
    public const string FunctionName = "ts_json_test";

    private const int FixedArguments = 4;
    private const int Undecided = -1;
    private const int MaxExactDigits = 18;
    private const int MaxLikePattern = 50_000;
    private const long MaxExactDouble = 1L << 53;
    private const double ClearlyApart = 1e-9;
    private const double SmallestClear = 1e-290;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void Run(nint context, int count, nint* arguments)
    {
        int result;
        try
        {
            result = count < FixedArguments ? Undecided : Evaluate(context, new ReadOnlySpan<nint>(arguments, count));
        }
        catch (Exception)
        {
            result = Undecided;
        }

        if (result != Undecided)
        {
            NativeFunctions.Return(context, result);
        }
    }

    private static int Evaluate(nint context, ReadOnlySpan<nint> arguments)
    {
        byte[]? decoded = null;
        ReadOnlySpan<byte> token = default;
        var argType = NativeFunctions.TypeOf(arguments[0]);
        JsonTokenKind kind;
        if (argType == raw.SQLITE_TEXT)
        {
            kind = JsonLookup.Find(NativeFunctions.Bytes(arguments[0]), NativeFunctions.Bytes(arguments[1]), out token);
        }
        else if (argType == raw.SQLITE_BLOB)
        {
            var blob = NativeFunctions.Bytes(arguments[0]);
            if (PayloadCodec.IsEncodedBlob(blob) && TryDecodeJsonBlob(context, blob, out var decodedUtf8))
            {
                decoded = decodedUtf8;
                kind = JsonLookup.Find(decoded, NativeFunctions.Bytes(arguments[1]), out token);
            }
            else
            {
                kind = JsonTokenKind.Undecided;
            }
        }
        else
        {
            kind = argType == raw.SQLITE_NULL ? JsonTokenKind.Absent : JsonTokenKind.Undecided;
        }

        _ = decoded;

        if (kind == JsonTokenKind.Undecided)
        {
            return Undecided;
        }

        var test = (JsonTest)NativeFunctions.Int64(arguments[2]);
        var literals = (JsonLiterals)NativeFunctions.Int64(arguments[3]);
        var values = arguments[FixedArguments..];
        var isNull = kind is JsonTokenKind.Absent or JsonTokenKind.Null;
        return test switch
        {
            JsonTest.Missing => Truth(isNull),
            JsonTest.Present => Truth(!isNull),
            JsonTest.Exists => Truth(kind != JsonTokenKind.Absent),
            JsonTest.NotExists => Truth(kind == JsonTokenKind.Absent),
            JsonTest.In => isNull ? Truth((literals & JsonLiterals.Null) != 0) : MatchesAny(kind, token, literals, values),
            JsonTest.NotIn => isNull ? Truth((literals & JsonLiterals.Null) == 0) : Not(MatchesAny(kind, token, literals, values)),
            JsonTest.ArrayContains => kind == JsonTokenKind.Array ? ArrayContains(token, literals, values) : 0,
            JsonTest.Contains or JsonTest.StartsWith or JsonTest.EndsWith or JsonTest.ContainsIgnoreCase =>
                isNull ? 0 : kind == JsonTokenKind.Text ? MatchesText(test, token, NativeFunctions.Bytes(values[0])) : Undecided,
            JsonTest.NotEqual => isNull ? 1 : Not(MatchesAny(kind, token, literals, values)),
            JsonTest.Equal => isNull ? 0 : MatchesAny(kind, token, literals, values),
            JsonTest.Greater or JsonTest.GreaterOrEqual or JsonTest.Less or JsonTest.LessOrEqual => isNull ? 0 : Ordered(test, kind, token, values[0]),
            _ => Undecided,
        };
    }

    private static int MatchesAny(JsonTokenKind kind, ReadOnlySpan<byte> token, JsonLiterals literals, ReadOnlySpan<nint> values) => kind switch
    {
        JsonTokenKind.True => Truth((literals & JsonLiterals.True) != 0),
        JsonTokenKind.False => Truth((literals & JsonLiterals.False) != 0),
        JsonTokenKind.Text => MatchesAnyText(token, values),
        JsonTokenKind.Integer => MatchesAnyInteger(token, values),
        JsonTokenKind.Real => MatchesAnyReal(token, values),
        _ => 0,
    };

    private static int MatchesAnyText(ReadOnlySpan<byte> token, ReadOnlySpan<nint> values)
    {
        var result = 0;
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var type = NativeFunctions.TypeOf(value);
            if (type == raw.SQLITE_TEXT)
            {
                if (token.SequenceEqual(NativeFunctions.Bytes(value)))
                {
                    return 1;
                }
            }
            else if (type is not (raw.SQLITE_INTEGER or raw.SQLITE_FLOAT))
            {
                result = Undecided;
            }
        }

        return result;
    }

    private static int MatchesAnyInteger(ReadOnlySpan<byte> token, ReadOnlySpan<nint> values)
    {
        var result = 0;
        var parsed = false;
        long number = 0;
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var type = NativeFunctions.TypeOf(value);
            if (type == raw.SQLITE_TEXT)
            {
                continue;
            }

            if (type is not (raw.SQLITE_INTEGER or raw.SQLITE_FLOAT))
            {
                result = Undecided;
                continue;
            }

            if (!parsed)
            {
                if (token.Length > MaxExactDigits || !Utf8Parser.TryParse(token, out number, out var used) || used != token.Length)
                {
                    return Undecided;
                }

                parsed = true;
            }

            if (type == raw.SQLITE_INTEGER)
            {
                if (number == NativeFunctions.Int64(value))
                {
                    return 1;
                }
            }
            else if (Math.Abs(number) > MaxExactDouble)
            {
                result = Undecided;
            }
            else if ((double)number == NativeFunctions.Double(value))
            {
                return 1;
            }
        }

        return result;
    }

    private static int MatchesAnyReal(ReadOnlySpan<byte> token, ReadOnlySpan<nint> values)
    {
        var result = 0;
        var parsed = false;
        double number = 0;
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var type = NativeFunctions.TypeOf(value);
            if (type == raw.SQLITE_TEXT)
            {
                continue;
            }

            if (type is not (raw.SQLITE_INTEGER or raw.SQLITE_FLOAT))
            {
                result = Undecided;
                continue;
            }

            if (!parsed)
            {
                if (!Utf8Parser.TryParse(token, out number, out var used) || used != token.Length || !double.IsFinite(number))
                {
                    return Undecided;
                }

                parsed = true;
            }

            var candidate = type == raw.SQLITE_INTEGER ? NativeFunctions.Int64(value) : NativeFunctions.Double(value);
            var comparable = CompareRealValues(number, candidate, out var order);
            if (comparable == Undecided)
            {
                result = Undecided;
            }
            else if (order == 0)
            {
                return 1;
            }
        }

        return result;
    }

    private static int Ordered(JsonTest test, JsonTokenKind kind, ReadOnlySpan<byte> token, nint value)
    {
        var comparable = kind is JsonTokenKind.Integer or JsonTokenKind.Real or JsonTokenKind.Text ? Compare(kind, token, value, out var order) : NotComparable(out order);
        return comparable != 1 ? comparable : Truth(test switch
        {
            JsonTest.Greater => order > 0,
            JsonTest.GreaterOrEqual => order >= 0,
            JsonTest.Less => order < 0,
            _ => order <= 0,
        });
    }

    private static int NotComparable(out int order)
    {
        order = 0;
        return 0;
    }

    private static int Compare(JsonTokenKind kind, ReadOnlySpan<byte> token, nint value, out int order)
    {
        order = 0;
        var type = NativeFunctions.TypeOf(value);
        if (type == raw.SQLITE_TEXT)
        {
            if (kind != JsonTokenKind.Text)
            {
                return 0;
            }

            order = token.SequenceCompareTo(NativeFunctions.Bytes(value));
            return 1;
        }

        if (type is not (raw.SQLITE_INTEGER or raw.SQLITE_FLOAT))
        {
            return Undecided;
        }

        if (kind == JsonTokenKind.Text)
        {
            return 0;
        }

        return kind == JsonTokenKind.Integer
            ? CompareInteger(token, value, type, out order)
            : CompareReal(token, type == raw.SQLITE_INTEGER ? NativeFunctions.Int64(value) : NativeFunctions.Double(value), out order);
    }

    private static int CompareInteger(ReadOnlySpan<byte> token, nint value, int type, out int order)
    {
        order = 0;
        if (token.Length > MaxExactDigits || !Utf8Parser.TryParse(token, out long number, out var used) || used != token.Length)
        {
            return Undecided;
        }

        if (type == raw.SQLITE_INTEGER)
        {
            order = number.CompareTo(NativeFunctions.Int64(value));
            return 1;
        }

        if (Math.Abs(number) > MaxExactDouble)
        {
            return Undecided;
        }

        order = ((double)number).CompareTo(NativeFunctions.Double(value));
        return 1;
    }

    private static int CompareReal(ReadOnlySpan<byte> token, double value, out int order)
    {
        order = 0;
        if (!Utf8Parser.TryParse(token, out double number, out var used) || used != token.Length || !double.IsFinite(number))
        {
            return Undecided;
        }

        return CompareRealValues(number, value, out order);
    }

    private static int CompareRealValues(double number, double value, out int order)
    {
        order = 0;
        if (!double.IsFinite(value))
        {
            return Undecided;
        }

        var scale = Math.Max(Math.Abs(number), Math.Abs(value));
        if (scale < SmallestClear || Math.Abs(number - value) <= scale * ClearlyApart)
        {
            return Undecided;
        }

        order = number.CompareTo(value);
        return 1;
    }

    private static int MatchesText(JsonTest test, ReadOnlySpan<byte> text, ReadOnlySpan<byte> value) => test switch
    {
        JsonTest.Contains => value.Contains((byte)0) ? Undecided : Truth(text.IndexOf(value) >= 0),
        JsonTest.StartsWith => value.Contains((byte)0) ? Undecided : Truth(text.StartsWith(value)),
        JsonTest.EndsWith => value.Contains((byte)0) ? Undecided : Truth(text.EndsWith(value)),
        _ => ContainsIgnoreCase(text, value),
    };

    private static int ContainsIgnoreCase(ReadOnlySpan<byte> text, ReadOnlySpan<byte> pattern)
    {
        if (pattern.Length is < 3 or > MaxLikePattern || pattern.ContainsAny((byte)'\\', (byte)0))
        {
            return Undecided;
        }

        var value = pattern[1..^1];
        var first = value[0];
        var other = Swap(first);
        while (text.Length >= value.Length)
        {
            var at = text[..(text.Length - value.Length + 1)].IndexOfAny(first, other);
            if (at < 0)
            {
                return 0;
            }

            if (SameIgnoringCase(text.Slice(at, value.Length), value))
            {
                return 1;
            }

            text = text[(at + 1)..];
        }

        return 0;
    }

    private static bool SameIgnoringCase(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i] && left[i] != Swap(right[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static byte Swap(byte value) => char.IsAsciiLetter((char)value) ? (byte)(value ^ 0x20) : value;

    private static int ArrayContains(ReadOnlySpan<byte> json, JsonLiterals literals, ReadOnlySpan<nint> values)
    {
        var at = JsonLookup.Skip(json, 1);
        if (at < json.Length && json[at] == (byte)']')
        {
            return 0;
        }

        var result = 0;
        while (at < json.Length)
        {
            var next = at;
            var kind = JsonLookup.Token(json, ref next, out var token);
            var matched = kind == JsonTokenKind.Undecided ? Undecided : MatchesAny(kind, token, literals, values);
            if (matched == 1)
            {
                return 1;
            }

            if (matched == Undecided)
            {
                result = Undecided;
            }

            at = JsonLookup.SkipValue(json, at);
            if (at < 0)
            {
                return Undecided;
            }

            at = JsonLookup.Skip(json, at);
            if (at < json.Length && json[at] == (byte)']')
            {
                return result;
            }

            if (at >= json.Length || json[at] != (byte)',')
            {
                return Undecided;
            }

            at = JsonLookup.Skip(json, at + 1);
        }

        return Undecided;
    }

    private static int Truth(bool value) => value ? 1 : 0;

    private static int Not(int value) => value == Undecided ? Undecided : 1 - value;

    private static bool TryDecodeJsonBlob(nint context, ReadOnlySpan<byte> blob, out byte[] decoded) =>
        PayloadCodec.TryDecodeToUtf8(blob, out decoded)
        || (PayloadCodec.TryReadDictId(blob, out var dictId)
            && NativeFunctions.TryLoadDictionaryFromContext(context, dictId)
            && PayloadCodec.TryDecodeToUtf8(blob, out decoded));
}
