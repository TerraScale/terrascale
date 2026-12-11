using System.Buffers.Binary;
using System.Text;

namespace TerraScale.Server.Features.Auth.Passkeys;

internal abstract record CborValue;

internal sealed record CborInt(long Value) : CborValue;

internal sealed record CborBytes(byte[] Value) : CborValue;

internal sealed record CborText(string Value) : CborValue;

internal sealed record CborArray(IReadOnlyList<CborValue> Items) : CborValue;

internal sealed record CborMap(IReadOnlyList<(CborValue Key, CborValue Value)> Entries) : CborValue
{
    public CborValue? FindText(string key)
    {
        foreach (var (k, v) in Entries)
        {
            if (k is CborText text && string.Equals(text.Value, key, StringComparison.Ordinal))
            {
                return v;
            }
        }

        return null;
    }

    public CborValue? FindInt(long key)
    {
        foreach (var (k, v) in Entries)
        {
            if (k is CborInt integer && integer.Value == key)
            {
                return v;
            }
        }

        return null;
    }
}

internal sealed record CborSimple(byte Value) : CborValue;

internal static class WebAuthnCbor
{
    private const int MaxDepth = 8;
    private const int MaxItems = 128;

    public static bool TryDecode(ReadOnlySpan<byte> data, out CborValue? value, out int consumed)
    {
        var offset = 0;
        if (TryReadValue(data, ref offset, 0, out value))
        {
            consumed = offset;
            return true;
        }

        value = null;
        consumed = 0;
        return false;
    }

    private static bool TryReadValue(ReadOnlySpan<byte> data, ref int offset, int depth, out CborValue? value)
    {
        value = null;
        if (depth > MaxDepth || offset >= data.Length)
        {
            return false;
        }

        var initial = data[offset++];
        var major = initial >> 5;
        var additional = initial & 0x1F;
        switch (major)
        {
            case 0:
                if (!TryReadArgument(data, ref offset, additional, out var unsignedVal) || unsignedVal > long.MaxValue)
                {
                    return false;
                }

                value = new CborInt((long)unsignedVal);
                return true;
            case 1:
                if (!TryReadArgument(data, ref offset, additional, out var negArg) || negArg > long.MaxValue)
                {
                    return false;
                }

                value = new CborInt(-1L - (long)negArg);
                return true;
            case 2:
                if (!TryReadLength(data, ref offset, additional, out var byteLen) || offset + byteLen > data.Length)
                {
                    return false;
                }

                value = new CborBytes(data.Slice(offset, byteLen).ToArray());
                offset += byteLen;
                return true;
            case 3:
                if (!TryReadLength(data, ref offset, additional, out var textLen) || offset + textLen > data.Length)
                {
                    return false;
                }

                value = new CborText(Encoding.UTF8.GetString(data.Slice(offset, textLen)));
                offset += textLen;
                return true;
            case 4:
                if (!TryReadLength(data, ref offset, additional, out var arrLen) || arrLen > MaxItems)
                {
                    return false;
                }

                var items = new CborValue[arrLen];
                for (var i = 0; i < arrLen; i++)
                {
                    if (!TryReadValue(data, ref offset, depth + 1, out var item) || item is null)
                    {
                        return false;
                    }

                    items[i] = item;
                }

                value = new CborArray(items);
                return true;
            case 5:
                if (!TryReadLength(data, ref offset, additional, out var mapLen) || mapLen > MaxItems)
                {
                    return false;
                }

                var entries = new (CborValue, CborValue)[mapLen];
                for (var i = 0; i < mapLen; i++)
                {
                    if (!TryReadValue(data, ref offset, depth + 1, out var k) || k is null
                        || !TryReadValue(data, ref offset, depth + 1, out var v) || v is null)
                    {
                        return false;
                    }

                    entries[i] = (k, v);
                }

                value = new CborMap(entries);
                return true;
            case 6:
                if (!TryReadArgument(data, ref offset, additional, out _))
                {
                    return false;
                }

                return TryReadValue(data, ref offset, depth + 1, out value);
            case 7:
                if (additional < 24)
                {
                    value = new CborSimple((byte)additional);
                    return true;
                }

                if (additional == 24 && offset < data.Length)
                {
                    value = new CborSimple(data[offset++]);
                    return true;
                }

                if (additional == 25 && offset + 2 <= data.Length)
                {
                    offset += 2;
                    value = new CborSimple(25);
                    return true;
                }

                if (additional == 26 && offset + 4 <= data.Length)
                {
                    offset += 4;
                    value = new CborSimple(26);
                    return true;
                }

                if (additional == 27 && offset + 8 <= data.Length)
                {
                    offset += 8;
                    value = new CborSimple(27);
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    private static bool TryReadLength(ReadOnlySpan<byte> data, ref int offset, int additional, out int length)
    {
        length = 0;
        if (!TryReadArgument(data, ref offset, additional, out var raw) || raw > int.MaxValue)
        {
            return false;
        }

        length = (int)raw;
        return true;
    }

    private static bool TryReadArgument(ReadOnlySpan<byte> data, ref int offset, int additional, out ulong value)
    {
        value = 0;
        if (additional < 24)
        {
            value = (ulong)additional;
            return true;
        }

        switch (additional)
        {
            case 24 when offset + 1 <= data.Length:
                value = data[offset++];
                return true;
            case 25 when offset + 2 <= data.Length:
                value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
                offset += 2;
                return true;
            case 26 when offset + 4 <= data.Length:
                value = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
                offset += 4;
                return true;
            case 27 when offset + 8 <= data.Length:
                value = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset, 8));
                offset += 8;
                return true;
            default:
                return false;
        }
    }
}
