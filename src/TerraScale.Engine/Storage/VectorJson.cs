using System.Buffers;
using System.Buffers.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TerraScale.Engine.Storage;

internal static class VectorJson
{
    private const ulong MaxExactMantissa = 1UL << 53;

    private static readonly double[] ExactPowersOfTen =
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
        1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
    ];

    private static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\n\r"u8);

    public static bool TryLocate(ReadOnlySpan<byte> json, byte[][] path, out bool isArray, out ReadOnlySpan<byte> array)
    {
        array = default;
        isArray = false;
        var reader = new Utf8JsonReader(json);
        try
        {
            if (!reader.Read())
            {
                return false;
            }

            var start = 0;
            var end = 0;
            for (var depth = 0; reader.TokenType == JsonTokenType.StartObject; depth++)
            {
                if (!MoveToProperty(ref reader, path[depth]))
                {
                    break;
                }

                if (depth < path.Length - 1)
                {
                    continue;
                }

                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    start = checked((int)reader.TokenStartIndex);
                    reader.Skip();
                    end = checked((int)reader.BytesConsumed);
                    isArray = true;
                }

                break;
            }

            while (reader.Read())
            {
            }

            array = json[start..end];
            return true;
        }
        catch (JsonException)
        {
            isArray = false;
            return false;
        }
    }

    private static bool MoveToProperty(ref Utf8JsonReader reader, byte[] name)
    {
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var matches = reader.ValueTextEquals(name);
            reader.Read();
            if (matches)
            {
                return true;
            }

            reader.Skip();
        }

        return false;
    }

    public static int MinifiedLength(ReadOnlySpan<byte> json)
    {
        if (json.IndexOfAny(Whitespace) < 0)
        {
            return json.Length;
        }

        var length = 0;
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var current = json[i];
            if (inString)
            {
                length++;
                if (current == (byte)'\\')
                {
                    i++;
                    length++;
                }
                else if (current == (byte)'"')
                {
                    inString = false;
                }

                continue;
            }

            inString = current == (byte)'"';
            length += IsWhitespace(current) ? 0 : 1;
        }

        return length;
    }

    public static bool StartsArray(ReadOnlySpan<byte> json)
    {
        var first = json.IndexOfAnyExcept(Whitespace);
        return first >= 0 && json[first] == (byte)'[';
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r';

    public static bool TryParseUnit(ReadOnlySpan<byte> encoded, Span<double> scratch, out double[]? unit)
    {
        if (PayloadCodec.IsBinaryVector(encoded))
        {
            if (PayloadCodec.TryDecodeVectorDoubles(encoded, out var decoded)
                && decoded.Length <= scratch.Length
                && TryNormalizeInPlace(decoded))
            {
                unit = decoded;
                return true;
            }

            unit = null;
            return false;
        }

        if (!TryParse(encoded, scratch, out var count, out var sumSq, out var maxAbs)
            || !TryNormalize(scratch[..count], sumSq, maxAbs))
        {
            unit = null;
            return false;
        }

        unit = scratch[..count].ToArray();
        return true;
    }

    public static bool TryNormalizeInPlace(Span<double> values)
    {
        if (values.IsEmpty)
        {
            return false;
        }

        var sumSq = 0d;
        var maxAbs = 0d;
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            if (!double.IsFinite(v))
            {
                return false;
            }

            var abs = Math.Abs(v);
            if (abs > maxAbs)
            {
                maxAbs = abs;
            }

            sumSq += v * v;
        }

        return TryNormalize(values, sumSq, maxAbs);
    }

    private static bool TryParse(ReadOnlySpan<byte> encoded, Span<double> dest, out int count, out double sumSq, out double maxAbs)
    {
        count = 0;
        sumSq = 0d;
        maxAbs = 0d;
        var pos = 0;
        var len = encoded.Length;
        while (pos < len && IsWhitespace(encoded[pos])) { pos++; }
        if (pos >= len || encoded[pos] != (byte)'[') { return false; }
        pos++;
        while (pos < len && IsWhitespace(encoded[pos])) { pos++; }
        if (pos >= len || encoded[pos] == (byte)']') { return false; }

        while (true)
        {
            if (!TryParseNumber(encoded, ref pos, out var value) || count >= dest.Length)
            {
                return false;
            }

            dest[count++] = value;
            var abs = Math.Abs(value);
            if (abs > maxAbs) { maxAbs = abs; }
            sumSq += value * value;
            while (pos < len && IsWhitespace(encoded[pos])) { pos++; }
            if (pos >= len) { return false; }
            var separator = encoded[pos++];
            if (separator == (byte)',')
            {
                while (pos < len && IsWhitespace(encoded[pos])) { pos++; }
                continue;
            }

            if (separator != (byte)']')
            {
                return false;
            }

            while (pos < len && IsWhitespace(encoded[pos])) { pos++; }
            return pos == len && maxAbs > 0d;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseNumber(ReadOnlySpan<byte> encoded, ref int pos, out double value)
    {
        var at = pos;
        var negative = (uint)at < (uint)encoded.Length && encoded[at] == (byte)'-';
        if (negative) { at++; }

        var mantissa = 0UL;
        var digits = 0;
        var decimals = 0;
        uint digit;
        while ((uint)at < (uint)encoded.Length && (digit = (uint)(encoded[at] - '0')) <= 9)
        {
            mantissa = (mantissa * 10) + digit;
            digits++;
            at++;
        }

        if (digits == 0)
        {
            value = 0d;
            return false;
        }

        if ((uint)at < (uint)encoded.Length && encoded[at] == (byte)'.')
        {
            at++;
            var first = at;
            while ((uint)at < (uint)encoded.Length && (digit = (uint)(encoded[at] - '0')) <= 9)
            {
                mantissa = (mantissa * 10) + digit;
                at++;
            }

            decimals = at - first;
        }

        if (digits + decimals > 19 || mantissa > MaxExactMantissa
            || ((uint)at < (uint)encoded.Length && (encoded[at] | 0x20) == (byte)'e'))
        {
            return TryParseNumberSlow(encoded, ref pos, out value);
        }

        var magnitude = mantissa / ExactPowersOfTen[decimals];
        value = negative ? -magnitude : magnitude;
        pos = at;
        return true;
    }

    private static bool TryParseNumberSlow(ReadOnlySpan<byte> encoded, ref int pos, out double value)
    {
        if (!Utf8Parser.TryParse(encoded[pos..], out value, out var consumed) || consumed == 0 || !double.IsFinite(value))
        {
            return false;
        }

        pos += consumed;
        return true;
    }

    private static bool TryNormalize(Span<double> values, double sumSq, double maxAbs)
    {
        if (maxAbs <= 0d || !double.IsFinite(maxAbs)) { return false; }
        if (sumSq > 0d && double.IsFinite(sumSq))
        {
            var invNorm = 1d / Math.Sqrt(sumSq);
            if (double.IsFinite(invNorm))
            {
                for (var i = 0; i < values.Length; i++) { values[i] *= invNorm; }
                return true;
            }
        }

        var scaledSum = 0d;
        for (var i = 0; i < values.Length; i++)
        {
            var scaled = values[i] / maxAbs;
            scaledSum += scaled * scaled;
        }

        if (scaledSum <= 0d || !double.IsFinite(scaledSum)) { return false; }
        var invSqrtScaled = 1d / Math.Sqrt(scaledSum);
        for (var i = 0; i < values.Length; i++) { values[i] = (values[i] / maxAbs) * invSqrtScaled; }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        var len = a.Length;
        var i = 0;
        var sum = 0d;
        if (Vector.IsHardwareAccelerated && len >= Vector<double>.Count)
        {
            var va = MemoryMarshal.Cast<double, Vector<double>>(a);
            var vb = MemoryMarshal.Cast<double, Vector<double>>(b)[..va.Length];
            var acc0 = Vector<double>.Zero;
            var acc1 = Vector<double>.Zero;
            var v = 0;
            var limit = va.Length - 1;
            for (; v < limit; v += 2)
            {
                acc0 += va[v] * vb[v];
                acc1 += va[v + 1] * vb[v + 1];
            }

            if (v < va.Length)
            {
                acc0 += va[v] * vb[v];
            }

            sum = Vector.Sum(acc0 + acc1);
            i = va.Length * Vector<double>.Count;
        }

        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }
}
