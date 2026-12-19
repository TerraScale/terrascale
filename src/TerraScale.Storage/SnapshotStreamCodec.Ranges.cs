using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Storage;

public sealed record SnapshotDirectory(string Sha256, ReadOnlyMemory<byte> Compressed);

public sealed record SnapshotBlock(long Offset, int Length, int RawLength, string Sha256);

public sealed record SnapshotRanges(int FrameBytes, int Levels, SnapshotBlock Root)
{
    public const int FrameSize = 512 * 1024;
    public const int LevelBits = 8;
    public const int Fanout = 1 << LevelBits;
    public const int VariableFrameSize = 0;
    internal const int DirectoryCapacity = 512;
    internal const int EntrySize = 56;
    private const int FixedEntrySize = 48;
    internal const int InlineLimit = 32 * EntrySize;

    public byte[]? InlineDirectory { get; init; }

    public bool HasValidRoot(long compressedBytes)
    {
        if (Root is null || Levels is < 0 or > 6 || FrameBytes is not (FrameSize or VariableFrameSize)
            || Root.Offset != compressedBytes - Root.Length)
        {
            return false;
        }

        return InlineDirectory is null ? Root.Length > 0
            : FrameBytes == VariableFrameSize && Levels > 0 && Root.Length == 0
                && InlineDirectory.Length is > 0 and <= InlineLimit && Root.RawLength == InlineDirectory.Length
                && Convert.ToHexStringLower(SHA256.HashData(InlineDirectory)) == Root.Sha256;
    }

    public SnapshotBlock? Child(ReadOnlySpan<byte> directory, int level, long offset, ref long start, ref long end)
    {
        if (FrameBytes == FrameSize)
        {
            var number = offset / FrameSize;
            var slot = (int)((number >> (level * LevelBits)) & (Fanout - 1));
            if (directory.Length % FixedEntrySize != 0 || directory.Length > Fanout * FixedEntrySize
                || slot >= directory.Length / FixedEntrySize)
            {
                return null;
            }

            return Decode(directory.Slice(slot * FixedEntrySize, FixedEntrySize));
        }

        if (directory.IsEmpty || directory.Length % EntrySize != 0 || directory.Length > DirectoryCapacity * EntrySize
            || FirstByte(directory, 0) != start)
        {
            return null;
        }

        var low = 0;
        var high = directory.Length / EntrySize;
        while (low + 1 < high)
        {
            var mid = (low + high) / 2;
            if (FirstByte(directory, mid) <= offset)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        var left = FirstByte(directory, low);
        var right = high == directory.Length / EntrySize ? end : FirstByte(directory, high);
        if (left < start || left > offset || right <= offset || right > end)
        {
            return null;
        }

        start = left;
        end = right;
        return Decode(directory.Slice(low * EntrySize, FixedEntrySize));
    }

    private static long FirstByte(ReadOnlySpan<byte> directory, int slot) =>
        BinaryPrimitives.ReadInt64LittleEndian(directory[(slot * EntrySize + FixedEntrySize)..]);

    private static SnapshotBlock Decode(ReadOnlySpan<byte> entry)
    {
        return new SnapshotBlock(BinaryPrimitives.ReadInt64LittleEndian(entry),
            BinaryPrimitives.ReadInt32LittleEndian(entry[8..]), BinaryPrimitives.ReadInt32LittleEndian(entry[12..]),
            Convert.ToHexStringLower(entry[16..]));
    }
}

public sealed partial class SnapshotStreamCodec
{
    private const int SeekableLevel = 3;
    private static readonly ConcurrentBag<Compressor> SeekableCompressorPool = [];
    private static int _pooledSeekableCompressors;

    private static Compressor RentSeekableCompressor()
    {
        if (SeekableCompressorPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledSeekableCompressors);
            return pooled;
        }

        var compressor = new Compressor(SeekableLevel);
        compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
        return compressor;
    }

    private static void ReturnSeekableCompressor(Compressor compressor)
    {
        if (Interlocked.Increment(ref _pooledSeekableCompressors) <= MaxPooledCompressors)
        {
            SeekableCompressorPool.Add(compressor);
            return;
        }

        Interlocked.Decrement(ref _pooledSeekableCompressors);
        compressor.Dispose();
    }

    private static async Task<ProducerResult> ProduceRangesAsync(string path, PipeWriter writer, CancellationTokenSource stop)
    {
        var token = stop.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(SnapshotFramePlanner.WindowBytes);
        var compressor = RentSeekableCompressor();
        var returnToPool = true;
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var frames = new RangeWriter(writer, compressor);
            long total = 0;
            while (true)
            {
                var count = await input.ReadAtLeastAsync(buffer.AsMemory(0, SnapshotFramePlanner.WindowBytes), SnapshotFramePlanner.WindowBytes, false, token).ConfigureAwait(false);
                if (total == 0 && !buffer.AsSpan(0, count).StartsWith(SqliteMagic))
                {
                    return await FailProducerAsync(writer, stop, "Invalid snapshot header.").ConfigureAwait(false);
                }

                if (count == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, count);
                frames.Add(buffer.AsSpan(0, count));
                total += count;
                await writer.FlushAsync(token).ConfigureAwait(false);
            }

            var ranges = frames.Finish();
            await writer.FlushAsync(token).ConfigureAwait(false);
            await writer.CompleteAsync().ConfigureAwait(false);
            return new ProducerResult(total, Convert.ToHexStringLower(hash.GetCurrentHash()), null, ranges, frames.Directories);
        }
        catch (OperationCanceledException ex)
        {
            await writer.CompleteAsync(ex).ConfigureAwait(false);
            return new ProducerResult(0, string.Empty, null);
        }
        catch (ZstdException ex)
        {
            returnToPool = false;
            compressor.Dispose();
            return await FailProducerAsync(writer, stop, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return await FailProducerAsync(writer, stop, ex.Message).ConfigureAwait(false);
        }
        finally
        {
            if (returnToPool)
            {
                ReturnSeekableCompressor(compressor);
            }

            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static bool TryDecodeBlock(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        var decoder = RentDecompressor();
        try
        {
            decoder.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, destination.Length <= SnapshotRanges.FrameSize ? 19 : 23);
            return decoder.TryUnwrap(compressed, destination, out var written) && written == destination.Length;
        }
        finally
        {
            decoder.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, MaxWindowLog);
            ReturnDecompressor(decoder);
        }
    }

    private sealed class RangeWriter(PipeWriter writer, Compressor compressor)
    {
        private readonly List<List<(SnapshotBlock Block, long Start)>> _levels = [[]];
        private SnapshotFramePlanner? _planner;
        private byte[]? _directory;
        public List<SnapshotDirectory> Directories { get; } = [];
        private long _rawOffset;
        private long _offset;

        public void Add(ReadOnlySpan<byte> data)
        {
            if (_rawOffset == 0 && data.Length <= SnapshotRanges.FrameSize)
            {
                AddBlock(0, Write(data, false), 0);
                return;
            }

            _planner ??= new SnapshotFramePlanner();
            _planner.Measure(data);
            for (var start = 0; start < data.Length;)
            {
                var end = _planner.NextBoundary(data, start, _rawOffset == 0);
                AddBlock(0, Write(data[start..end], false), _rawOffset);
                _rawOffset += end - start;
                start = end;
            }
        }

        public SnapshotRanges Finish()
        {
            for (var level = 0; ; level++)
            {
                var blocks = _levels[level];
                if (level == _levels.Count - 1 && blocks.Count == 1)
                {
                    return new SnapshotRanges(level == 0 ? SnapshotRanges.FrameSize : SnapshotRanges.VariableFrameSize,
                        level, blocks[0].Block);
                }

                if (level == _levels.Count - 1 && blocks.Count > 1 && blocks.Count * SnapshotRanges.EntrySize <= SnapshotRanges.InlineLimit)
                {
                    var directory = new byte[blocks.Count * SnapshotRanges.EntrySize];
                    EncodeDirectory(blocks, directory);
                    var root = new SnapshotBlock(_offset, 0, directory.Length, Convert.ToHexStringLower(SHA256.HashData(directory)));
                    return new SnapshotRanges(SnapshotRanges.VariableFrameSize, level + 1, root) { InlineDirectory = directory };
                }

                if (blocks.Count > 0)
                {
                    FlushDirectory(level);
                }
            }
        }

        private void AddBlock(int level, SnapshotBlock block, long start)
        {
            if (level == _levels.Count)
            {
                _levels.Add([]);
            }

            _levels[level].Add((block, start));
            if (_levels[level].Count == SnapshotRanges.DirectoryCapacity)
            {
                FlushDirectory(level);
            }
        }

        private void FlushDirectory(int level)
        {
            var blocks = _levels[level];
            _directory ??= new byte[SnapshotRanges.DirectoryCapacity * SnapshotRanges.EntrySize];
            var directory = _directory.AsSpan(0, blocks.Count * SnapshotRanges.EntrySize);
            var first = blocks[0].Start;
            EncodeDirectory(blocks, directory);
            blocks.Clear();
            AddBlock(level + 1, Write(directory, true), first);
        }

        private static void EncodeDirectory(List<(SnapshotBlock Block, long Start)> blocks, Span<byte> entry)
        {
            foreach (var (block, start) in blocks)
            {
                BinaryPrimitives.WriteInt64LittleEndian(entry, block.Offset);
                BinaryPrimitives.WriteInt32LittleEndian(entry[8..], block.Length);
                BinaryPrimitives.WriteInt32LittleEndian(entry[12..], block.RawLength);
                Convert.FromHexString(block.Sha256, entry[16..], out _, out _);
                BinaryPrimitives.WriteInt64LittleEndian(entry[48..], start);
                entry = entry[SnapshotRanges.EntrySize..];
            }
        }

        private SnapshotBlock Write(ReadOnlySpan<byte> data, bool skippable)
        {
            var prefix = skippable ? 8 : 0;
            var buffer = writer.GetSpan(prefix + Compressor.GetCompressBound(data.Length));
            var length = compressor.Wrap(data, buffer[prefix..]);
            if (skippable)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0x184D2A50);
                BinaryPrimitives.WriteInt32LittleEndian(buffer[4..], length);
            }

            var sha = Convert.ToHexStringLower(SHA256.HashData(buffer.Slice(prefix, length)));
            if (skippable)
            {
                var directory = new SnapshotDirectory(sha, buffer.Slice(prefix, length).ToArray());
                if (Directories.Count < 16)
                {
                    Directories.Add(directory);
                }
                else
                {
                    Directories[^1] = directory;
                }
            }

            var result = new SnapshotBlock(_offset + prefix, length, data.Length, sha);
            writer.Advance(prefix + length);
            _offset += prefix + length;
            return result;
        }
    }
}
