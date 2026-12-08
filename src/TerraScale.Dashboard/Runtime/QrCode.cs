using System.Globalization;
using System.Text;

namespace TerraScale.Dashboard.Runtime;

public readonly record struct QrTooLong(int Bytes, int MaxBytes);

public readonly union QrEncodeOutcome(QrCode, QrTooLong);

public sealed class QrCode
{
    private const int MinVersion = 1;
    private const int MaxVersion = 40;
    private const int QuietZone = 4;

    private static readonly int[] EccCodewordsPerBlock =
    [
        -1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26,
        26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28,
    ];

    private static readonly int[] ErrorCorrectionBlocks =
    [
        -1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16,
        17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49,
    ];

    private readonly bool[,] modules;
    private readonly bool[,] reserved;

    private QrCode(int version)
    {
        Version = version;
        Size = version * 4 + 17;
        modules = new bool[Size, Size];
        reserved = new bool[Size, Size];
    }

    public int Version { get; }

    public int Size { get; }

    public int ViewSize => Size + QuietZone * 2;

    public bool this[int x, int y] => modules[y, x];

    public static QrEncodeOutcome Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var data = Encoding.UTF8.GetBytes(text);
        for (var version = MinVersion; version <= MaxVersion; version++)
        {
            var capacityBits = DataCodewords(version) * 8;
            var countBits = version < 10 ? 8 : 16;
            if (4 + countBits + data.Length * 8 <= capacityBits)
            {
                var code = new QrCode(version);
                code.Draw(Codewords(data, version, countBits, capacityBits));
                return code;
            }
        }

        return new QrTooLong(data.Length, (DataCodewords(MaxVersion) * 8 - 20) / 8);
    }

    public string SvgPath()
    {
        var path = new StringBuilder();
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (modules[y, x])
                {
                    path.Append(CultureInfo.InvariantCulture, $"M{x + QuietZone},{y + QuietZone}h1v1h-1z");
                }
            }
        }

        return path.ToString();
    }

    private static int RawDataModules(int version)
    {
        var result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            var alignments = version / 7 + 2;
            result -= (25 * alignments - 10) * alignments - 55;
            if (version >= 7)
            {
                result -= 36;
            }
        }

        return result;
    }

    private static int DataCodewords(int version) =>
        RawDataModules(version) / 8 - EccCodewordsPerBlock[version] * ErrorCorrectionBlocks[version];

    private static byte[] Codewords(byte[] data, int version, int countBits, int capacityBits)
    {
        var bits = new List<bool>(capacityBits);
        Append(bits, 0b0100, 4);
        Append(bits, data.Length, countBits);
        foreach (var value in data)
        {
            Append(bits, value, 8);
        }

        Append(bits, 0, Math.Min(4, capacityBits - bits.Count));
        Append(bits, 0, (8 - bits.Count % 8) % 8);
        for (var pad = 0xEC; bits.Count < capacityBits; pad ^= 0xEC ^ 0x11)
        {
            Append(bits, pad, 8);
        }

        var packed = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++)
        {
            packed[i >> 3] |= (byte)((bits[i] ? 1 : 0) << (7 - (i & 7)));
        }

        return Interleave(packed, version);
    }

    private static void Append(List<bool> bits, int value, int length)
    {
        for (var i = length - 1; i >= 0; i--)
        {
            bits.Add(((value >> i) & 1) != 0);
        }
    }

    private static byte[] Interleave(byte[] data, int version)
    {
        var blockCount = ErrorCorrectionBlocks[version];
        var eccLength = EccCodewordsPerBlock[version];
        var rawCodewords = RawDataModules(version) / 8;
        var shortBlocks = blockCount - rawCodewords % blockCount;
        var shortLength = rawCodewords / blockCount;
        var divisor = Divisor(eccLength);
        var blocks = new List<byte[]>(blockCount);
        for (int i = 0, offset = 0; i < blockCount; i++)
        {
            var dataLength = shortLength - eccLength + (i < shortBlocks ? 0 : 1);
            var chunk = data.AsSpan(offset, dataLength);
            offset += dataLength;
            var block = new byte[shortLength + 1];
            chunk.CopyTo(block);
            Remainder(chunk, divisor).CopyTo(block, shortLength + 1 - eccLength);
            blocks.Add(block);
        }

        var result = new byte[rawCodewords];
        var written = 0;
        for (var i = 0; i <= shortLength; i++)
        {
            for (var j = 0; j < blockCount; j++)
            {
                if (i != shortLength - eccLength || j >= shortBlocks)
                {
                    result[written++] = blocks[j][i];
                }
            }
        }

        return result;
    }

    private static byte[] Divisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = Multiply(result[j], root);
                if (j + 1 < degree)
                {
                    result[j] ^= result[j + 1];
                }
            }

            root = Multiply(root, 0x02);
        }

        return result;
    }

    private static byte[] Remainder(ReadOnlySpan<byte> data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var value in data)
        {
            var factor = value ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < result.Length; i++)
            {
                result[i] ^= Multiply(divisor[i], factor);
            }
        }

        return result;
    }

    private static byte Multiply(int x, int y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }

        return (byte)z;
    }

    private void Draw(byte[] codewords)
    {
        DrawFunctionPatterns();
        DrawCodewords(codewords);
        var best = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < Masks.Length; mask++)
        {
            ApplyMask(mask);
            DrawFormat(mask);
            var penalty = Penalty();
            if (penalty < bestPenalty)
            {
                best = mask;
                bestPenalty = penalty;
            }

            ApplyMask(mask);
        }

        ApplyMask(best);
        DrawFormat(best);
    }

    private void Set(int x, int y, bool dark)
    {
        modules[y, x] = dark;
        reserved[y, x] = true;
    }

    private void DrawFunctionPatterns()
    {
        for (var i = 0; i < Size; i++)
        {
            Set(6, i, i % 2 == 0);
            Set(i, 6, i % 2 == 0);
        }

        DrawFinder(3, 3);
        DrawFinder(Size - 4, 3);
        DrawFinder(3, Size - 4);
        var positions = AlignmentPositions();
        for (var i = 0; i < positions.Length; i++)
        {
            for (var j = 0; j < positions.Length; j++)
            {
                if (!((i == 0 && j == 0) || (i == 0 && j == positions.Length - 1) || (i == positions.Length - 1 && j == 0)))
                {
                    DrawAlignment(positions[i], positions[j]);
                }
            }
        }

        DrawFormat(0);
        DrawVersion();
    }

    private void DrawFinder(int x, int y)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
                if (x + dx is var xx && xx >= 0 && xx < Size && y + dy is var yy && yy >= 0 && yy < Size)
                {
                    Set(xx, yy, distance != 2 && distance != 4);
                }
            }
        }
    }

    private void DrawAlignment(int x, int y)
    {
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                Set(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        }
    }

    private int[] AlignmentPositions()
    {
        if (Version == 1)
        {
            return [];
        }

        var count = Version / 7 + 2;
        var step = (Version * 8 + count * 3 + 5) / (count * 4 - 4) * 2;
        var result = new int[count];
        result[0] = 6;
        for (int i = count - 1, position = Size - 7; i >= 1; i--, position -= step)
        {
            result[i] = position;
        }

        return result;
    }

    private void DrawFormat(int mask)
    {
        var data = mask;
        var remainder = data;
        for (var i = 0; i < 10; i++)
        {
            remainder = (remainder << 1) ^ ((remainder >> 9) * 0x537);
        }

        var bits = ((data << 10) | remainder) ^ 0x5412;
        for (var i = 0; i <= 5; i++)
        {
            Set(8, i, Bit(bits, i));
        }

        Set(8, 7, Bit(bits, 6));
        Set(8, 8, Bit(bits, 7));
        Set(7, 8, Bit(bits, 8));
        for (var i = 9; i < 15; i++)
        {
            Set(14 - i, 8, Bit(bits, i));
        }

        for (var i = 0; i < 8; i++)
        {
            Set(Size - 1 - i, 8, Bit(bits, i));
        }

        for (var i = 8; i < 15; i++)
        {
            Set(8, Size - 15 + i, Bit(bits, i));
        }

        Set(8, Size - 8, true);
    }

    private void DrawVersion()
    {
        if (Version < 7)
        {
            return;
        }

        var remainder = Version;
        for (var i = 0; i < 12; i++)
        {
            remainder = (remainder << 1) ^ ((remainder >> 11) * 0x1F25);
        }

        var bits = (Version << 12) | remainder;
        for (var i = 0; i < 18; i++)
        {
            var a = Size - 11 + i % 3;
            var b = i / 3;
            Set(a, b, Bit(bits, i));
            Set(b, a, Bit(bits, i));
        }
    }

    private void DrawCodewords(byte[] codewords)
    {
        var index = 0;
        for (var right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (var vertical = 0; vertical < Size; vertical++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? Size - 1 - vertical : vertical;
                    if (!reserved[y, x] && index < codewords.Length * 8)
                    {
                        modules[y, x] = Bit(codewords[index >> 3], 7 - (index & 7));
                        index++;
                    }
                }
            }
        }
    }

    private void ApplyMask(int mask)
    {
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (!reserved[y, x] && Masks[mask](x, y))
                {
                    modules[y, x] = !modules[y, x];
                }
            }
        }
    }

    private static readonly Func<int, int, bool>[] Masks =
    [
        static (x, y) => (x + y) % 2 == 0,
        static (_, y) => y % 2 == 0,
        static (x, _) => x % 3 == 0,
        static (x, y) => (x + y) % 3 == 0,
        static (x, y) => (x / 3 + y / 2) % 2 == 0,
        static (x, y) => x * y % 2 + x * y % 3 == 0,
        static (x, y) => (x * y % 2 + x * y % 3) % 2 == 0,
        static (x, y) => ((x + y) % 2 + x * y % 3) % 2 == 0,
    ];

    private int Penalty()
    {
        var penalty = 0;
        var dark = 0;
        for (var a = 0; a < Size; a++)
        {
            penalty += LinePenalty(i => modules[a, i]) + LinePenalty(i => modules[i, a]);
            for (var b = 0; b < Size; b++)
            {
                dark += modules[a, b] ? 1 : 0;
                if (a + 1 < Size && b + 1 < Size && modules[a, b] == modules[a, b + 1] && modules[a, b] == modules[a + 1, b] && modules[a, b] == modules[a + 1, b + 1])
                {
                    penalty += 3;
                }
            }
        }

        var total = Size * Size;
        return penalty + (Math.Abs(dark * 20 - total * 10) + total - 1) / total * 10 - 10;
    }

    private int LinePenalty(Func<int, bool> at)
    {
        var penalty = 0;
        var run = 1;
        for (var i = 1; i <= Size; i++)
        {
            if (i < Size && at(i) == at(i - 1))
            {
                run++;
                continue;
            }

            penalty += run >= 5 ? run - 2 : 0;
            run = 1;
        }

        for (var i = -4; i < Size; i++)
        {
            if (Matches(at, i, FinderLeft) || Matches(at, i, FinderRight))
            {
                penalty += 40;
            }
        }

        return penalty;
    }

    private static readonly bool[] FinderLeft = [false, false, false, false, true, false, true, true, true, false, true];

    private static readonly bool[] FinderRight = [true, false, true, true, true, false, true, false, false, false, false];

    private bool Matches(Func<int, bool> at, int start, bool[] pattern)
    {
        for (var k = 0; k < pattern.Length; k++)
        {
            var i = start + k;
            var value = i >= 0 && i < Size && at(i);
            if (value != pattern[k])
            {
                return false;
            }
        }

        return true;
    }

    private static bool Bit(int value, int index) => ((value >> index) & 1) != 0;
}
