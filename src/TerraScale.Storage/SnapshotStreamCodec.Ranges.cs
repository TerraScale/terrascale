using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Storage;

public sealed record SnapshotBlock(long Offset, int Length, int RawLength, string Sha256);

public sealed record SnapshotRanges(int FrameBytes, int Levels, SnapshotBlock Root)
{
    public const int FrameSize = 512 * 1024;
    public const int LevelBits = 8;
    public const int Fanout = 1 << LevelBits;
    internal const int EntrySize = 48;

    public static SnapshotBlock? Child(ReadOnlySpan<byte> directory, int slot)
    {
        if (directory.Length % EntrySize != 0 || directory.Length > Fanout * EntrySize
            || slot < 0 || slot >= directory.Length / EntrySize)
        {
            return null;
        }

        var entry = directory.Slice(slot * EntrySize, EntrySize);
        return new SnapshotBlock(BinaryPrimitives.ReadInt64LittleEndian(entry),
            BinaryPrimitives.ReadInt32LittleEndian(entry[8..]), BinaryPrimitives.ReadInt32LittleEndian(entry[12..]),
            Convert.ToHexStringLower(entry[16..]));
    }
}

public sealed partial class SnapshotStreamCodec
{
    private static async Task<ProducerResult> ProduceRangesAsync(string path, PipeWriter writer, CancellationTokenSource stop)
    {
        var token = stop.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(SnapshotRanges.FrameSize);
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var compressor = new Compressor(3);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
            var frames = new RangeWriter(writer, compressor);
            long total = 0;
            while (true)
            {
                var count = await input.ReadAtLeastAsync(buffer.AsMemory(0, SnapshotRanges.FrameSize), SnapshotRanges.FrameSize, false, token).ConfigureAwait(false);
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
            return new ProducerResult(total, Convert.ToHexStringLower(hash.GetCurrentHash()), null, ranges);
        }
        catch (OperationCanceledException ex)
        {
            await writer.CompleteAsync(ex).ConfigureAwait(false);
            return new ProducerResult(0, string.Empty, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or InvalidDataException)
        {
            return await FailProducerAsync(writer, stop, ex.Message).ConfigureAwait(false);
        }
        finally
        {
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
        private readonly List<List<SnapshotBlock>> _levels = [[]];
        private long _offset;

        public void Add(ReadOnlySpan<byte> data) => AddBlock(0, Write(data, false));

        public SnapshotRanges Finish()
        {
            for (var level = 0; ; level++)
            {
                var blocks = _levels[level];
                if (level == _levels.Count - 1 && blocks.Count == 1)
                {
                    return new SnapshotRanges(SnapshotRanges.FrameSize, level, blocks[0]);
                }

                if (blocks.Count > 0)
                {
                    FlushDirectory(level);
                }
            }
        }

        private void AddBlock(int level, SnapshotBlock block)
        {
            if (level == _levels.Count)
            {
                _levels.Add([]);
            }

            _levels[level].Add(block);
            if (_levels[level].Count == SnapshotRanges.Fanout)
            {
                FlushDirectory(level);
            }
        }

        private void FlushDirectory(int level)
        {
            var blocks = _levels[level];
            Span<byte> directory = stackalloc byte[blocks.Count * SnapshotRanges.EntrySize];
            var entry = directory;
            foreach (var block in blocks)
            {
                BinaryPrimitives.WriteInt64LittleEndian(entry, block.Offset);
                BinaryPrimitives.WriteInt32LittleEndian(entry[8..], block.Length);
                BinaryPrimitives.WriteInt32LittleEndian(entry[12..], block.RawLength);
                Convert.FromHexString(block.Sha256, entry[16..], out _, out _);
                entry = entry[SnapshotRanges.EntrySize..];
            }

            blocks.Clear();
            AddBlock(level + 1, Write(directory, true));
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
            var result = new SnapshotBlock(_offset + prefix, length, data.Length, sha);
            writer.Advance(prefix + length);
            _offset += prefix + length;
            return result;
        }
    }
}
