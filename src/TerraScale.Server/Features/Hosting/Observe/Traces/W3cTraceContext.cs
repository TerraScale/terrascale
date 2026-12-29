using System.Security.Cryptography;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal readonly record struct W3cTraceparent(
    byte Version,
    string TraceId,
    string ParentSpanId,
    byte Flags)
{
    public bool Sampled => (Flags & 0x01) != 0;
}

internal static class W3cTraceContext
{
    public const string HeaderName = "traceparent";
    public const int TraceIdHexLength = 32;
    public const int SpanIdHexLength = 16;
    private const int StandardLength = 55;

    public static bool TryParseTraceparent(string? header, out W3cTraceparent parsed)
    {
        parsed = default;
        if (string.IsNullOrEmpty(header))
        {
            return false;
        }

        var span = header.AsSpan().Trim();
        if (span.Length < StandardLength)
        {
            return false;
        }

        if (span[2] != '-' || span[35] != '-' || span[52] != '-')
        {
            return false;
        }

        if (!TryParseHexByte(span[..2], out var version) || version == 0xFF)
        {
            return false;
        }

        if (version == 0x00 && span.Length != StandardLength)
        {
            return false;
        }

        if (version > 0x00 && span.Length > StandardLength && span[StandardLength] != '-')
        {
            return false;
        }

        var traceSpan = span.Slice(3, TraceIdHexLength);
        if (!IsValidTraceId(traceSpan))
        {
            return false;
        }

        var parentSpan = span.Slice(36, SpanIdHexLength);
        if (!IsValidSpanId(parentSpan))
        {
            return false;
        }

        if (!TryParseHexByte(span.Slice(53, 2), out var flags))
        {
            return false;
        }

        parsed = new W3cTraceparent(version, traceSpan.ToString(), parentSpan.ToString(), flags);
        return true;
    }

    public static bool IsValidTraceId(ReadOnlySpan<char> value)
    {
        if (value.Length != TraceIdHexLength)
        {
            return false;
        }

        var nonZero = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!IsLowerHex(c))
            {
                return false;
            }

            if (c != '0')
            {
                nonZero = true;
            }
        }

        return nonZero;
    }

    public static bool IsValidSpanId(ReadOnlySpan<char> value)
    {
        if (value.Length != SpanIdHexLength)
        {
            return false;
        }

        var nonZero = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!IsLowerHex(c))
            {
                return false;
            }

            if (c != '0')
            {
                nonZero = true;
            }
        }

        return nonZero;
    }

    public static string NewTraceId()
    {
        Span<byte> bytes = stackalloc byte[16];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            if (!IsAllZero(bytes))
            {
                return Convert.ToHexStringLower(bytes);
            }
        }
    }

    public static string NewSpanId()
    {
        Span<byte> bytes = stackalloc byte[8];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            if (!IsAllZero(bytes))
            {
                return Convert.ToHexStringLower(bytes);
            }
        }
    }

    public static string FormatTraceparent(string traceId, string spanId, bool sampled) =>
        $"00-{traceId}-{spanId}-{(sampled ? "01" : "00")}";

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseHexByte(ReadOnlySpan<char> chars, out byte value)
    {
        value = 0;
        if (chars.Length != 2)
        {
            return false;
        }

        var hi = HexDigit(chars[0]);
        var lo = HexDigit(chars[1]);
        if (hi < 0 || lo < 0)
        {
            return false;
        }

        value = (byte)((hi << 4) | lo);
        return true;
    }

    private static int HexDigit(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1,
    };

    private static bool IsLowerHex(char c) =>
        c is (>= '0' and <= '9') or (>= 'a' and <= 'f');
}
