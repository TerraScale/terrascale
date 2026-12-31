namespace TerraScale.Hosting;

internal static class WasmExceptionTags
{
    public static bool HasDefinedTag(ReadOnlySpan<byte> sections)
    {
        var found = false;
        var previous = 0;
        while (!sections.IsEmpty)
        {
            var id = sections[0];
            sections = sections[1..];
            if (!ReadUnsigned(ref sections, out var size) || size > sections.Length)
            {
                return false;
            }

            var payload = sections[..(int)size];
            sections = sections[(int)size..];
            if (id == 0)
            {
                continue;
            }

            var order = id switch
            {
                <= 5 => id,
                13 => 6,
                <= 9 => id + 1,
                12 => 11,
                <= 11 => id + 2,
                _ => 0
            };
            if (order <= previous || payload.IsEmpty)
            {
                return false;
            }

            previous = order;
            if (id != 13)
            {
                continue;
            }

            if (!ReadUnsigned(ref payload, out var count) || count is 0 or > 100_000 || count > payload.Length / 2)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                if (payload.IsEmpty || payload[0] != 0)
                {
                    return false;
                }

                payload = payload[1..];
                if (!ReadUnsigned(ref payload, out _))
                {
                    return false;
                }
            }

            if (!payload.IsEmpty)
            {
                return false;
            }

            found = true;
        }

        return found;
    }

    private static bool ReadUnsigned(ref ReadOnlySpan<byte> bytes, out uint value)
    {
        value = 0;
        for (var shift = 0; shift <= 28 && !bytes.IsEmpty; shift += 7)
        {
            var next = bytes[0];
            bytes = bytes[1..];
            if (shift == 28 && next > 15)
            {
                return false;
            }

            value |= (uint)(next & 127) << shift;
            if (next < 128)
            {
                return true;
            }
        }

        return false;
    }
}
