using System.Runtime.CompilerServices;

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal static class CustomMetricHistogram
{
    public const int SubBits = 4;
    public const int SubCount = 1 << SubBits;
    public const int MinExp = -10;
    public const int MaxExp = 30;
    public const int ExpCount = MaxExp - MinExp;
    public const int ZeroOrNegativeIndex = 0;
    public const int UnderflowIndex = 1;
    public const int FirstExpIndex = 2;
    public const int OverflowIndex = FirstExpIndex + (ExpCount * SubCount);
    public const int BucketCount = OverflowIndex + 1;
    private const byte BlobVersion = 1;

    private static readonly double[] LowerBounds = BuildLowerBounds();
    private static readonly double[] UpperBounds = BuildUpperBounds();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexFor(double value)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            return ZeroOrNegativeIndex;
        }

        var bits = (ulong)BitConverter.DoubleToInt64Bits(value);
        var exp = (int)((bits >> 52) & 0x7FF) - 1023;
        if (exp < MinExp)
        {
            return UnderflowIndex;
        }

        if (exp >= MaxExp)
        {
            return OverflowIndex;
        }

        var sub = (int)((bits >> (52 - SubBits)) & (SubCount - 1));
        return FirstExpIndex + ((exp - MinExp) << SubBits) + sub;
    }

    public static byte[] EncodeSparse(ReadOnlySpan<long> counts)
    {
        var nonZero = 0;
        for (var i = 0; i < counts.Length && i < BucketCount; i++)
        {
            if (counts[i] > 0)
            {
                nonZero++;
            }
        }

        if (nonZero == 0)
        {
            return [];
        }

        var buffer = new byte[1 + 5 + (nonZero * 15)];
        var offset = 0;
        buffer[offset++] = BlobVersion;
        offset += WriteVarint(buffer.AsSpan(offset), (ulong)nonZero);
        var prev = 0;
        for (var i = 0; i < counts.Length && i < BucketCount; i++)
        {
            var count = counts[i];
            if (count <= 0)
            {
                continue;
            }

            offset += WriteVarint(buffer.AsSpan(offset), (ulong)(i - prev));
            offset += WriteVarint(buffer.AsSpan(offset), (ulong)count);
            prev = i;
        }

        return buffer.AsSpan(0, offset).ToArray();
    }

    public static void DecodeSparseInto(ReadOnlySpan<byte> blob, Span<long> target)
    {
        if (blob.IsEmpty || blob[0] != BlobVersion)
        {
            return;
        }

        var offset = 1;
        if (!TryReadVarint(blob, ref offset, out var pairCount) || pairCount > BucketCount)
        {
            return;
        }

        var index = 0;
        for (ulong i = 0; i < pairCount; i++)
        {
            if (!TryReadVarint(blob, ref offset, out var delta)
                || !TryReadVarint(blob, ref offset, out var count))
            {
                return;
            }

            if (delta > (ulong)(BucketCount - index))
            {
                return;
            }

            index += (int)delta;
            if (index >= target.Length)
            {
                return;
            }

            if (count <= (ulong)long.MaxValue)
            {
                target[index] += (long)count;
            }
        }
    }

    public static long[] ToPairs(ReadOnlySpan<long> counts)
    {
        var nonZero = 0;
        for (var i = 0; i < counts.Length && i < BucketCount; i++)
        {
            if (counts[i] > 0)
            {
                nonZero++;
            }
        }

        if (nonZero == 0)
        {
            return [];
        }

        var pairs = new long[nonZero * 2];
        var offset = 0;
        for (var i = 0; i < counts.Length && i < BucketCount; i++)
        {
            var count = counts[i];
            if (count <= 0)
            {
                continue;
            }

            pairs[offset++] = i;
            pairs[offset++] = count;
        }

        return pairs;
    }

    public static void AddPairsInto(ReadOnlySpan<long> pairs, Span<long> target)
    {
        var limit = pairs.Length & ~1;
        for (var i = 0; i < limit; i += 2)
        {
            var index = pairs[i];
            var count = pairs[i + 1];
            if (index >= 0 && index < target.Length && count > 0)
            {
                target[(int)index] += count;
            }
        }
    }

    public static (double P50, double P95, double P99) ComputeQuantiles(
        ReadOnlySpan<long> counts,
        double min,
        double max)
    {
        long total = 0;
        var length = Math.Min(counts.Length, BucketCount);
        for (var i = 0; i < length; i++)
        {
            total += counts[i];
        }

        if (total == 0)
        {
            return (0, 0, 0);
        }

        if (total == 1 || min >= max)
        {
            var single = Round(min);
            return (single, single, single);
        }

        var cursor = new Cursor(counts[..length], total, min, max);
        return (cursor.At(0.50), cursor.At(0.95), cursor.At(0.99));
    }

    public static double Round(double value) =>
        Math.Round(CustomMetricValidation.Saturate(value), 6, MidpointRounding.AwayFromZero);

    private ref struct Cursor(ReadOnlySpan<long> counts, long total, double min, double max)
    {
        private readonly ReadOnlySpan<long> _counts = counts;
        private readonly long _total = total;
        private readonly double _min = min;
        private readonly double _max = max;
        private int _index;
        private long _cumulative;

        public double At(double quantile)
        {
            var target = quantile * _total;
            while (_index < _counts.Length)
            {
                var count = _counts[_index];
                if (count > 0 && _cumulative + count >= target)
                {
                    var lower = _index == ZeroOrNegativeIndex ? _min : Math.Max(_min, LowerBounds[_index]);
                    var upper = _index == ZeroOrNegativeIndex
                        ? Math.Min(_max, 0.0)
                        : _index == OverflowIndex
                            ? Math.Max(lower, _max)
                            : Math.Min(_max, UpperBounds[_index]);
                    if (upper < lower)
                    {
                        upper = lower;
                    }

                    var fraction = Math.Clamp((target - _cumulative) / count, 0.0, 1.0);
                    return Round(lower + ((upper - lower) * fraction));
                }

                _cumulative += count;
                _index++;
            }

            return Round(_max);
        }
    }

    private static double[] BuildLowerBounds()
    {
        var bounds = new double[BucketCount];
        bounds[ZeroOrNegativeIndex] = double.NegativeInfinity;
        bounds[UnderflowIndex] = 0.0;
        for (var e = 0; e < ExpCount; e++)
        {
            var scale = Math.Pow(2.0, MinExp + e);
            for (var s = 0; s < SubCount; s++)
            {
                bounds[FirstExpIndex + (e << SubBits) + s] = scale * (1.0 + (s / (double)SubCount));
            }
        }

        bounds[OverflowIndex] = Math.Pow(2.0, MaxExp);
        return bounds;
    }

    private static double[] BuildUpperBounds()
    {
        var bounds = new double[BucketCount];
        bounds[ZeroOrNegativeIndex] = 0.0;
        bounds[UnderflowIndex] = Math.Pow(2.0, MinExp);
        for (var e = 0; e < ExpCount; e++)
        {
            var scale = Math.Pow(2.0, MinExp + e);
            for (var s = 0; s < SubCount; s++)
            {
                bounds[FirstExpIndex + (e << SubBits) + s] = scale * (1.0 + ((s + 1) / (double)SubCount));
            }
        }

        bounds[OverflowIndex] = double.PositiveInfinity;
        return bounds;
    }

    private static int WriteVarint(Span<byte> dest, ulong value)
    {
        var written = 0;
        while (value >= 0x80)
        {
            dest[written++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }

        dest[written++] = (byte)value;
        return written;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> src, ref int offset, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (offset < src.Length)
        {
            var b = src[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
            if (shift >= 64)
            {
                return false;
            }
        }

        return false;
    }
}
