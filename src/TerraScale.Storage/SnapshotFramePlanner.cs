using System.Buffers.Binary;

namespace TerraScale.Storage;

internal sealed class SnapshotFramePlanner
{
    internal const int WindowBytes = 4 * SnapshotRanges.FrameSize;
    private const int Page = 4096;
    private const int MaxPages = SnapshotRanges.FrameSize / Page;
    private const int MinPages = 32;
    private const int TargetPages = 40;
    private const int SplitThreshold = 30;
    private readonly int[] _samples = new int[8192];
    private readonly int[] _crossings = new int[WindowBytes / Page + 1];

    internal void Measure(ReadOnlySpan<byte> data)
    {
        Array.Clear(_samples);
        Array.Clear(_crossings);
        for (var i = 0; i <= data.Length - sizeof(ulong); i++)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            var hash = unchecked(word * 2654435761u);
            if (word == 0 || (hash >> 24) != 0)
            {
                continue;
            }

            ref var sample = ref _samples[hash & (_samples.Length - 1)];
            var previous = sample - 1;
            sample = i + 1;
            if (previous >= 0 && previous / Page != i / Page
                && BinaryPrimitives.ReadUInt64LittleEndian(data[previous..]) == BinaryPrimitives.ReadUInt64LittleEndian(data[i..]))
            {
                _crossings[previous / Page + 1]++;
                _crossings[i / Page + 1]--;
            }
        }

        for (var i = 1; i < _crossings.Length; i++)
        {
            _crossings[i] += _crossings[i - 1];
        }
    }

    internal int NextBoundary(ReadOnlySpan<byte> data, int offset, bool first)
    {
        var start = offset / Page;
        var end = (data.Length + Page - 1) / Page;
        if (first)
        {
            var dense = 0;
            for (var i = MinPages; i < MaxPages; i++)
            {
                dense = data.Slice(i * Page, Page).Count((byte)0) < Page * 3 / 5 ? dense + 1 : 0;
                if (dense == 10)
                {
                    return (i + 1 - dense) * Page;
                }
            }

            return SnapshotRanges.FrameSize;
        }

        if (end - start < 2 * MinPages)
        {
            return data.Length;
        }

        var limit = Math.Min(start + MaxPages, end - MinPages);
        var best = start + MinPages;
        var bestScore = long.MaxValue;
        for (var cut = best; cut <= limit; cut++)
        {
            var pages = cut - start;
            var score = _crossings[cut] * 100L + Math.Max(0, pages - 48) * SplitThreshold;
            if (score < bestScore || (score == bestScore && Math.Abs(pages - TargetPages) < Math.Abs(best - start - TargetPages)))
            {
                bestScore = score;
                best = cut;
            }
        }

        return end - start <= MaxPages && _crossings[best] > SplitThreshold ? data.Length : best * Page;
    }
}
