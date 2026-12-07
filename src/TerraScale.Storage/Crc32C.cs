using System.Buffers.Binary;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace TerraScale.Storage;

internal static class Crc32C
{
    private const uint Polynomial = 0x82F63B78u;

    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data) => Append(0u, data);

    public static uint Append(uint crc, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return crc;
        }

        if (Sse42.X64.IsSupported)
        {
            return AppendSse42X64(crc, data);
        }

        if (Sse42.IsSupported)
        {
            return AppendSse42(crc, data);
        }

        if (Crc32.Arm64.IsSupported)
        {
            return AppendArm64(crc, data);
        }

        if (Crc32.IsSupported)
        {
            return AppendArm32(crc, data);
        }

        return AppendSoftware(crc, data);
    }

    public static string ToBase64(uint crc)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, crc);
        return Convert.ToBase64String(bytes);
    }

    private static uint AppendSse42X64(uint crc, ReadOnlySpan<byte> data)
    {
        ulong state = ~crc;
        var offset = 0;
        while (data.Length - offset >= 8)
        {
            state = Sse42.X64.Crc32(state, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8)));
            offset += 8;
        }

        var state32 = (uint)state;
        while (data.Length - offset >= 4)
        {
            state32 = Sse42.Crc32(state32, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            offset += 4;
        }

        while (offset < data.Length)
        {
            state32 = Sse42.Crc32(state32, data[offset]);
            offset++;
        }

        return ~state32;
    }

    private static uint AppendSse42(uint crc, ReadOnlySpan<byte> data)
    {
        var state = ~crc;
        var offset = 0;
        while (data.Length - offset >= 4)
        {
            state = Sse42.Crc32(state, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            offset += 4;
        }

        while (offset < data.Length)
        {
            state = Sse42.Crc32(state, data[offset]);
            offset++;
        }

        return ~state;
    }

    private static uint AppendArm64(uint crc, ReadOnlySpan<byte> data)
    {
        var state = ~crc;
        var offset = 0;
        while (data.Length - offset >= 8)
        {
            state = Crc32.Arm64.ComputeCrc32C(state, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8)));
            offset += 8;
        }

        while (data.Length - offset >= 4)
        {
            state = Crc32.ComputeCrc32C(state, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            offset += 4;
        }

        while (offset < data.Length)
        {
            state = Crc32.ComputeCrc32C(state, data[offset]);
            offset++;
        }

        return ~state;
    }

    private static uint AppendArm32(uint crc, ReadOnlySpan<byte> data)
    {
        var state = ~crc;
        var offset = 0;
        while (data.Length - offset >= 4)
        {
            state = Crc32.ComputeCrc32C(state, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            offset += 4;
        }

        while (offset < data.Length)
        {
            state = Crc32.ComputeCrc32C(state, data[offset]);
            offset++;
        }

        return ~state;
    }

    private static uint AppendSoftware(uint crc, ReadOnlySpan<byte> data)
    {
        var table = Table;
        var state = ~crc;
        var offset = 0;
        while (data.Length - offset >= 8)
        {
            var lo = state ^ BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
            var hi = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            state = table[(7 * 256) + (lo & 0xFF)]
                ^ table[(6 * 256) + ((lo >> 8) & 0xFF)]
                ^ table[(5 * 256) + ((lo >> 16) & 0xFF)]
                ^ table[(4 * 256) + (lo >> 24)]
                ^ table[(3 * 256) + (hi & 0xFF)]
                ^ table[(2 * 256) + ((hi >> 8) & 0xFF)]
                ^ table[(1 * 256) + ((hi >> 16) & 0xFF)]
                ^ table[(0 * 256) + (hi >> 24)];
            offset += 8;
        }

        while (offset < data.Length)
        {
            state = table[(state ^ data[offset]) & 0xFF] ^ (state >> 8);
            offset++;
        }

        return ~state;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
            {
                c = (c & 1u) != 0 ? (c >> 1) ^ Polynomial : c >> 1;
            }

            table[i] = c;
        }

        for (var slice = 1; slice < 8; slice++)
        {
            var prevBase = (slice - 1) * 256;
            var curBase = slice * 256;
            for (var i = 0; i < 256; i++)
            {
                var prev = table[prevBase + i];
                table[curBase + i] = table[prev & 0xFF] ^ (prev >> 8);
            }
        }

        return table;
    }
}
