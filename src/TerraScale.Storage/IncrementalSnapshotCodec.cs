using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Storage;

public sealed class SnapshotBlockIndex
{
    public const int MinBlockSize = 4096;

    public const int MaxBlockSize = 65536;

    public const int HashBytes = 16;

    public const int MaxBlocks = 262_144;

    public const long MaxCompressedBytes = 4L * 1024 * 1024;

    private const int HeaderBytes = 8 + 4 + 8 + 4 + 32;

    private static ReadOnlySpan<byte> Magic => "TSIDX01\0"u8;

    public SnapshotBlockIndex(int blockSize, long rawBytes, int blockCount, string rawSha256, byte[] hashes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, MinBlockSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(blockSize, MaxBlockSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(rawBytes, SnapshotStreamCodec.MagicLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(blockCount, MaxBlocks);
        ArgumentException.ThrowIfNullOrEmpty(rawSha256);
        ArgumentNullException.ThrowIfNull(hashes);
        if (hashes.Length != blockCount * HashBytes)
        {
            throw new ArgumentException("Block hash buffer length does not match block count.", nameof(hashes));
        }

        BlockSize = blockSize;
        RawBytes = rawBytes;
        BlockCount = blockCount;
        RawSha256 = rawSha256;
        Hashes = hashes;
    }

    public int BlockSize { get; }

    public long RawBytes { get; }

    public int BlockCount { get; }

    public string RawSha256 { get; }

    internal byte[] Hashes { get; }

    public static int ChooseBlockSize(long rawBytes)
    {
        if (rawBytes <= 64L * 1024 * 1024)
        {
            return MinBlockSize;
        }

        if (rawBytes <= 256L * 1024 * 1024)
        {
            return 16_384;
        }

        return MaxBlockSize;
    }

    public static bool IsValidBlockSize(int blockSize) =>
        blockSize is >= MinBlockSize and <= MaxBlockSize && (blockSize & (blockSize - 1)) == 0;

    public static int ExpectedBlockCount(long rawBytes, int blockSize) =>
        (int)((rawBytes + blockSize - 1) / blockSize);

    public static int ExpectedBlockLength(long rawBytes, int blockSize, int blockIndex)
    {
        var offset = (long)blockIndex * blockSize;
        var remaining = rawBytes - offset;
        return remaining >= blockSize ? blockSize : (int)remaining;
    }

    public ReadOnlySpan<byte> BlockHash(int blockIndex) =>
        Hashes.AsSpan(blockIndex * HashBytes, HashBytes);

    public byte[] Compress()
    {
        var rawLength = HeaderBytes + Hashes.Length;
        var raw = ArrayPool<byte>.Shared.Rent(rawLength);
        try
        {
            var span = raw.AsSpan(0, rawLength);
            Magic.CopyTo(span);
            BinaryPrimitives.WriteInt32LittleEndian(span[8..12], BlockSize);
            BinaryPrimitives.WriteInt64LittleEndian(span[12..20], RawBytes);
            BinaryPrimitives.WriteInt32LittleEndian(span[20..24], BlockCount);
            var shaBytes = Convert.FromHexString(RawSha256);
            shaBytes.CopyTo(span[24..56]);
            Hashes.AsSpan().CopyTo(span[HeaderBytes..]);

            var bound = Compressor.GetCompressBound(rawLength);
            var rented = ArrayPool<byte>.Shared.Rent(bound);
            try
            {
                using var compressor = new Compressor(SnapshotStreamCodec.Level);
                var written = compressor.Wrap(span, rented);
                return rented.AsSpan(0, written).ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    public static BlockIndexParseOutcome Decompress(ReadOnlySpan<byte> compressed)
    {
        if (compressed.Length == 0 || compressed.Length > MaxCompressedBytes)
        {
            return new SnapshotCorrupt("Snapshot block index is empty or exceeds size limit.");
        }

        var maxRaw = HeaderBytes + (MaxBlocks * HashBytes);
        byte[]? rented = null;
        try
        {
            using var input = new MemoryStream(compressed.ToArray(), writable: false);
            using var decompressor = SnapshotStreamCodec.CreateBoundedDecompressionStream(input, StorageStreams.BufferBytes, leaveOpen: true);
            using var output = new MemoryStream();
            rented = ArrayPool<byte>.Shared.Rent(StorageStreams.BufferBytes);
            int read;
            while ((read = decompressor.Read(rented, 0, StorageStreams.BufferBytes)) > 0)
            {
                if (output.Length + read > maxRaw)
                {
                    return new SnapshotCorrupt("Decompressed snapshot block index exceeds size limit.");
                }

                output.Write(rented, 0, read);
            }

            if (output.Length < HeaderBytes)
            {
                return new SnapshotCorrupt("Snapshot block index is truncated.");
            }

            var span = output.GetBuffer().AsSpan(0, (int)output.Length);
            if (!span[..8].SequenceEqual(Magic))
            {
                return new SnapshotCorrupt("Snapshot block index has invalid magic header.");
            }

            var blockSize = BinaryPrimitives.ReadInt32LittleEndian(span[8..12]);
            var rawBytes = BinaryPrimitives.ReadInt64LittleEndian(span[12..20]);
            var blockCount = BinaryPrimitives.ReadInt32LittleEndian(span[20..24]);
            if (!IsValidBlockSize(blockSize)
                || rawBytes < SnapshotStreamCodec.MagicLength
                || blockCount <= 0
                || blockCount > MaxBlocks)
            {
                return new SnapshotCorrupt("Snapshot block index header values are out of range.");
            }

            var expectedBlocks = (rawBytes + blockSize - 1) / blockSize;
            if (expectedBlocks != blockCount)
            {
                return new SnapshotCorrupt("Snapshot block index count does not match raw byte length.");
            }

            var expectedLength = HeaderBytes + (blockCount * HashBytes);
            if (span.Length != expectedLength)
            {
                return new SnapshotCorrupt("Snapshot block index payload length does not match header.");
            }

            var rawSha = Convert.ToHexStringLower(span[24..56]);
            var hashes = span[HeaderBytes..].ToArray();
            return new SnapshotBlockIndex(blockSize, rawBytes, blockCount, rawSha, hashes);
        }
        catch (Exception ex) when (ex is ZstdException or InvalidDataException or EndOfStreamException)
        {
            return new SnapshotCorrupt($"Snapshot block index decompression failed: {ex.Message}");
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}

public readonly union BlockIndexParseOutcome(SnapshotBlockIndex, SnapshotCorrupt);

public readonly union BuildBlockIndexOutcome(SnapshotBlockIndex, SnapshotCodecError);

public readonly union DownloadBlockIndexOutcome(SnapshotBlockIndex, SnapshotNotFound, SnapshotCorrupt, StorageError);

public readonly union UploadBlockIndexOutcome(ObjectPutResult, SnapshotCodecError, StorageError);

public readonly record struct UploadedDeltaInfo(
    string Key,
    string ETag,
    long RawBytes,
    long CompressedBytes,
    long ChangedBytes,
    int ChangedBlocks,
    string RawSha256,
    string CompressedSha256,
    SnapshotBlockIndex Index);

public readonly record struct DeltaFallbackRequired(
    string Reason,
    long RawBytes,
    long ChangedBytes,
    string RawSha256,
    SnapshotBlockIndex Index);

public readonly union UploadDeltaOutcome(
    UploadedDeltaInfo,
    DeltaFallbackRequired,
    SnapshotCodecError,
    StorageError);

public readonly record struct AppliedDeltaInfo(
    long TargetRawBytes,
    long CompressedBytes,
    int ChangedBlocks,
    string TargetRawSha256,
    string CompressedSha256);

public readonly union ApplyDeltaOutcome(
    AppliedDeltaInfo,
    SnapshotNotFound,
    SnapshotCorrupt,
    StorageError);

public readonly record struct MergedDeltaInfo(
    string Key,
    string ETag,
    long TargetRawBytes,
    long CompressedBytes,
    long ChangedBytes,
    int ChangedBlocks,
    string TargetRawSha256,
    string CompressedSha256);

public readonly record struct MergeFallbackRequired(string Reason);

public readonly union MergeDeltaOutcome(
    MergedDeltaInfo,
    MergeFallbackRequired,
    SnapshotNotFound,
    SnapshotCorrupt,
    StorageError);

public readonly record struct VerifiedSnapshotFile(long RawBytes, string RawSha256);

public readonly union VerifySnapshotFileOutcome(VerifiedSnapshotFile, SnapshotCorrupt, StorageError);

public readonly record struct CompressedSnapshotFile(string Path, long CompressedBytes, string CompressedSha256);

public readonly union CompressSnapshotFileOutcome(CompressedSnapshotFile, SnapshotCodecError);

public static partial class IncrementalSnapshotCodec
{
    public const string DeltaContentType = "application/zstd";

    public const string IndexContentType = "application/zstd";

    private const int DeltaHeaderBytes = 8 + 4 + 8 + 8 + 32 + 32 + 4;

    private static ReadOnlySpan<byte> DeltaMagic => "TSDLT01\0"u8;

    public static async ValueTask<BuildBlockIndexOutcome> BuildIndexFromFileAsync(
        string rawPath,
        int? preferredBlockSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawPath);
        try
        {
            var info = new FileInfo(rawPath);
            if (!info.Exists)
            {
                return new SnapshotCodecError($"Snapshot source '{rawPath}' does not exist.");
            }

            var rawBytes = info.Length;
            if (rawBytes < SnapshotStreamCodec.MagicLength)
            {
                return new SnapshotCodecError("Snapshot source is shorter than the SQLite header.");
            }

            var blockSize = preferredBlockSize is { } chosen && SnapshotBlockIndex.IsValidBlockSize(chosen)
                ? chosen
                : SnapshotBlockIndex.ChooseBlockSize(rawBytes);
            var blockCountLong = (rawBytes + blockSize - 1) / blockSize;
            if (blockCountLong > SnapshotBlockIndex.MaxBlocks)
            {
                blockSize = SnapshotBlockIndex.MaxBlockSize;
                blockCountLong = (rawBytes + blockSize - 1) / blockSize;
                if (blockCountLong > SnapshotBlockIndex.MaxBlocks)
                {
                    return new SnapshotCodecError("Snapshot exceeds maximum supported block index size.");
                }
            }

            var blockCount = (int)blockCountLong;
            var hashes = new byte[blockCount * SnapshotBlockIndex.HashBytes];
            var buffer = ArrayPool<byte>.Shared.Rent(blockSize);
            try
            {
                await using var stream = new FileStream(
                    rawPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    StorageStreams.BufferBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var fullHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var blockDigest = new byte[SHA256.HashSizeInBytes];
                long totalRead = 0;
                for (var blockIndex = 0; blockIndex < blockCount; blockIndex++)
                {
                    var expectedLen = SnapshotBlockIndex.ExpectedBlockLength(rawBytes, blockSize, blockIndex);
                    var filled = await ReadExactOrShortAsync(stream, buffer.AsMemory(0, expectedLen), cancellationToken).ConfigureAwait(false);
                    if (filled != expectedLen)
                    {
                        return new SnapshotCodecError("Snapshot file size changed while building block index.");
                    }

                    var chunk = buffer.AsSpan(0, filled);
                    if (blockIndex == 0 && !chunk[..SnapshotStreamCodec.MagicLength].SequenceEqual(SnapshotStreamCodec.SqliteMagic))
                    {
                        return new SnapshotCodecError("Snapshot source is not a SQLite database.");
                    }

                    fullHash.AppendData(chunk);
                    SHA256.HashData(chunk, blockDigest);
                    blockDigest.AsSpan(0, SnapshotBlockIndex.HashBytes).CopyTo(hashes.AsSpan(blockIndex * SnapshotBlockIndex.HashBytes, SnapshotBlockIndex.HashBytes));
                    totalRead += filled;
                }

                if (totalRead != rawBytes)
                {
                    return new SnapshotCodecError("Snapshot file length mismatch while building block index.");
                }

                Span<byte> fullDigest = stackalloc byte[SHA256.HashSizeInBytes];
                fullHash.GetHashAndReset(fullDigest);
                return new SnapshotBlockIndex(blockSize, rawBytes, blockCount, Convert.ToHexStringLower(fullDigest), hashes);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SnapshotCodecError(ex.Message);
        }
    }

    public static async ValueTask<UploadBlockIndexOutcome> UploadIndexAsync(
        ObjectStoreClient store,
        string indexKey,
        SnapshotBlockIndex index,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(indexKey);
        ArgumentNullException.ThrowIfNull(index);
        byte[] compressed;
        try
        {
            compressed = index.Compress();
        }
        catch (ZstdException ex)
        {
            return new SnapshotCodecError(ex.Message);
        }

        if (compressed.Length > SnapshotBlockIndex.MaxCompressedBytes)
        {
            return new SnapshotCodecError("Compressed block index exceeds size bound.");
        }

        var put = await store.PutBytesAsync(
            indexKey,
            compressed,
            new ObjectPutOptions(
                ContentType: IndexContentType,
                ContentLength: compressed.Length,
                MaxBytes: SnapshotBlockIndex.MaxCompressedBytes,
                SkipSidecar: true),
            cancellationToken).ConfigureAwait(false);
        return put switch
        {
            ObjectPutResult ok => ok,
            StorageError error => error,
        };
    }

    public static async ValueTask<DownloadBlockIndexOutcome> DownloadIndexAsync(
        ObjectStoreClient store,
        string indexKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(indexKey);
        var fetched = await store.GetBytesAsync(indexKey, SnapshotBlockIndex.MaxCompressedBytes, skipSidecar: true, cancellationToken)
            .ConfigureAwait(false);
        return fetched switch
        {
            ObjectBytes bytes => SnapshotBlockIndex.Decompress(bytes.Content) switch
            {
                SnapshotBlockIndex parsed => parsed,
                SnapshotCorrupt corrupt => corrupt,
            },
            ObjectNotFound nf => new SnapshotNotFound(nf.Key),
            StorageError error => error,
        };
    }

    public static async ValueTask<VerifySnapshotFileOutcome> VerifySqliteFileAsync(
        string path,
        long expectedRawBytes,
        string expectedRawSha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var buffer = ArrayPool<byte>.Shared.Rent(StorageStreams.BufferBytes);
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            var magicCheck = new byte[SnapshotStreamCodec.MagicLength];
            var magicFilled = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, StorageStreams.BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (magicFilled < SnapshotStreamCodec.MagicLength)
                {
                    var take = Math.Min(SnapshotStreamCodec.MagicLength - magicFilled, read);
                    buffer.AsSpan(0, take).CopyTo(magicCheck.AsSpan(magicFilled));
                    magicFilled += take;
                }

                hash.AppendData(buffer, 0, read);
                total += read;
                if (expectedRawBytes > 0 && total > expectedRawBytes)
                {
                    return new SnapshotCorrupt($"Reconstructed snapshot exceeds expected {expectedRawBytes.ToString(CultureInfo.InvariantCulture)} bytes.");
                }
            }

            if (magicFilled < SnapshotStreamCodec.MagicLength || !magicCheck.AsSpan().SequenceEqual(SnapshotStreamCodec.SqliteMagic))
            {
                return new SnapshotCorrupt("Reconstructed snapshot is missing the SQLite header.");
            }

            if (expectedRawBytes > 0 && total != expectedRawBytes)
            {
                return new SnapshotCorrupt($"Reconstructed snapshot is {total.ToString(CultureInfo.InvariantCulture)} bytes; expected {expectedRawBytes.ToString(CultureInfo.InvariantCulture)}.");
            }

            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            hash.GetHashAndReset(digest);
            var sha = Convert.ToHexStringLower(digest);
            if (!string.IsNullOrEmpty(expectedRawSha256)
                && !string.Equals(sha, expectedRawSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new SnapshotCorrupt($"Reconstructed snapshot SHA-256 {sha} does not match expected {expectedRawSha256}.");
            }

            return new VerifiedSnapshotFile(total, sha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async ValueTask<CompressSnapshotFileOutcome> CompressFileToTempAsync(
        string rawPath,
        string compressedPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawPath);
        ArgumentException.ThrowIfNullOrEmpty(compressedPath);
        var buffer = ArrayPool<byte>.Shared.Rent(StorageStreams.BufferBytes);
        try
        {
            if (Path.GetDirectoryName(compressedPath) is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
            }

            long compressedBytes;
            string compressedSha;
            await using (var input = new FileStream(
                rawPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(
                compressedPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var hashingOut = new HashingWriteStream(output))
            {
                await using (var compressor = new CompressionStream(hashingOut, SnapshotStreamCodec.Level, StorageStreams.BufferBytes, leaveOpen: true))
                {
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(0, StorageStreams.BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await compressor.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }

                await hashingOut.FlushAsync(cancellationToken).ConfigureAwait(false);
                compressedBytes = hashingOut.BytesWritten;
                compressedSha = hashingOut.HashHex();
            }

            return new CompressedSnapshotFile(compressedPath, compressedBytes, compressedSha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException)
        {
            StorageStreams.DeleteQuietly(compressedPath);
            return new SnapshotCodecError(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<int> ReadExactOrShortAsync(Stream stream, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = await stream.ReadAsync(destination[total..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private sealed class HashingWriteStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public long BytesWritten { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public string HashHex()
        {
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            _hash.GetCurrentHash(digest);
            return Convert.ToHexStringLower(digest);
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _hash.AppendData(buffer, offset, count);
            BytesWritten += count;
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            BytesWritten += buffer.Length;
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _hash.AppendData(buffer.Span);
            BytesWritten += buffer.Length;
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _hash.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
