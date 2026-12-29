using System.Numerics;
using System.Runtime.CompilerServices;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal static class AppDurationHistogram
{
    public const int SubBits = 4;
    public const int SubCount = 1 << SubBits;
    public const int BaseShift = 3;
    public const int FirstExp = BaseShift + SubBits;
    public const int GroupCount = 21;
    public const int BucketCount = (GroupCount * SubCount) + 1;
    public const int OverflowIndex = BucketCount - 1;
    public const long MinSamples = 20;
    private const byte BlobVersion = 1;

    private static readonly long[] LowerBoundsUs = BuildLowerBounds();
    private static readonly long[] UpperBoundsUs = BuildUpperBounds();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexFor(long microseconds)
    {
        if (microseconds <= 0)
        {
            return 0;
        }

        var u = (ulong)microseconds;
        var msb = 63 - BitOperations.LeadingZeroCount(u);
        if (msb < FirstExp)
        {
            return (int)(u >> BaseShift);
        }

        var group = msb - FirstExp + 1;
        if (group >= GroupCount)
        {
            return OverflowIndex;
        }

        var shift = msb - SubBits;
        var sub = (int)((u >> shift) & (SubCount - 1));
        return (group << SubBits) + sub;
    }

    public static double LowerBoundMs(int index) => LowerBoundsUs[Math.Clamp(index, 0, OverflowIndex)] / 1000.0;

    public static double UpperBoundMs(int index) => UpperBoundsUs[Math.Clamp(index, 0, OverflowIndex)] / 1000.0;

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

    public static (double P50Ms, double P95Ms, double P99Ms, double AvgMs, double MaxMs, long Samples) Compute(
        ReadOnlySpan<long> counts,
        long durationSumUs,
        long maxDurationUs)
    {
        long total = 0;
        var length = Math.Min(counts.Length, BucketCount);
        for (var i = 0; i < length; i++)
        {
            total += counts[i];
        }

        var maxMs = Round(Math.Max(0, maxDurationUs) / 1000.0);
        if (total == 0)
        {
            return (0, 0, 0, 0, maxMs, 0);
        }

        var avgMs = Round(Math.Max(0, durationSumUs) / 1000.0 / total);
        if (total < MinSamples)
        {
            return (0, 0, 0, avgMs, maxMs, total);
        }

        var cursor = new Cursor(counts[..length], total, Math.Max(0, maxDurationUs));
        return (cursor.At(0.50), cursor.At(0.95), cursor.At(0.99), avgMs, maxMs, total);
    }

    public static double Round(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);

    private ref struct Cursor(ReadOnlySpan<long> counts, long total, long maxUs)
    {
        private readonly ReadOnlySpan<long> _counts = counts;
        private readonly long _total = total;
        private readonly long _maxUs = maxUs;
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
                    var lower = (double)LowerBoundsUs[_index];
                    var upper = _index == OverflowIndex
                        ? Math.Max(lower, _maxUs)
                        : (double)UpperBoundsUs[_index];
                    if (_cumulative + count == _total && _maxUs > lower && _maxUs < upper)
                    {
                        if (count == 1)
                        {
                            return Round(_maxUs / 1000.0);
                        }

                        upper = _maxUs;
                    }

                    var fraction = Math.Clamp((target - _cumulative) / count, 0.0, 1.0);
                    var valueUs = lower + ((upper - lower) * fraction);
                    return Round(valueUs / 1000.0);
                }

                _cumulative += count;
                _index++;
            }

            return Round(_maxUs / 1000.0);
        }
    }

    private static long[] BuildLowerBounds()
    {
        var bounds = new long[BucketCount];
        var linearStep = 1L << BaseShift;
        for (var i = 0; i < SubCount; i++)
        {
            bounds[i] = i * linearStep;
        }

        for (var group = 1; group < GroupCount; group++)
        {
            var exp = FirstExp + group - 1;
            var groupBase = 1L << exp;
            var step = 1L << (exp - SubBits);
            for (var sub = 0; sub < SubCount; sub++)
            {
                bounds[(group << SubBits) + sub] = groupBase + (sub * step);
            }
        }

        bounds[OverflowIndex] = 1L << (FirstExp + GroupCount - 1);
        return bounds;
    }

    private static long[] BuildUpperBounds()
    {
        var bounds = new long[BucketCount];
        var linearStep = 1L << BaseShift;
        for (var i = 0; i < SubCount; i++)
        {
            bounds[i] = (i + 1) * linearStep;
        }

        for (var group = 1; group < GroupCount; group++)
        {
            var exp = FirstExp + group - 1;
            var groupBase = 1L << exp;
            var step = 1L << (exp - SubBits);
            for (var sub = 0; sub < SubCount; sub++)
            {
                bounds[(group << SubBits) + sub] = groupBase + ((sub + 1) * step);
            }
        }

        bounds[OverflowIndex] = 1L << (FirstExp + GroupCount - 1);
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
