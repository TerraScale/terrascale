using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using ZstdSharp;

namespace TerraScale.Storage;

public static partial class IncrementalSnapshotCodec
{
    public static async ValueTask<UploadDeltaOutcome> BuildAndUploadDeltaAsync(
        ObjectStoreClient store,
        string deltaKey,
        string rawPath,
        SnapshotBlockIndex parentIndex,
        double maxDeltaRatio,
        long maxCompressedBytes,
        long? maxTargetCompressedBytes,
        string workDirectory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(deltaKey);
        ArgumentException.ThrowIfNullOrEmpty(rawPath);
        ArgumentNullException.ThrowIfNull(parentIndex);
        ArgumentException.ThrowIfNullOrEmpty(workDirectory);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var fileInfo = new FileInfo(rawPath);
        if (!fileInfo.Exists)
        {
            return new SnapshotCodecError($"Snapshot source '{rawPath}' does not exist.");
        }

        var rawBytes = fileInfo.Length;
        if (rawBytes < SnapshotStreamCodec.MagicLength)
        {
            return new SnapshotCodecError("Snapshot source is shorter than the SQLite header.");
        }

        var blockSize = parentIndex.BlockSize;
        var blockCountLong = (rawBytes + blockSize - 1) / blockSize;
        if (blockCountLong > SnapshotBlockIndex.MaxBlocks)
        {
            var freshIndex = await BuildIndexFromFileAsync(rawPath, null, cancellationToken).ConfigureAwait(false);
            return freshIndex switch
            {
                SnapshotBlockIndex built => new DeltaFallbackRequired(
                    "Snapshot block count exceeds incremental index bound.",
                    rawBytes,
                    rawBytes,
                    built.RawSha256,
                    built),
                SnapshotCodecError error => error,
            };
        }

        var blockCount = (int)blockCountLong;
        var hashes = new byte[blockCount * SnapshotBlockIndex.HashBytes];
        var changedIndices = new List<int>();
        long changedBytes = 0;
        string rawSha;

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
            var parentLastBlockLen = SnapshotBlockIndex.ExpectedBlockLength(parentIndex.RawBytes, blockSize, parentIndex.BlockCount - 1);

            for (var blockIndex = 0; blockIndex < blockCount; blockIndex++)
            {
                var expectedLen = SnapshotBlockIndex.ExpectedBlockLength(rawBytes, blockSize, blockIndex);
                var filled = await ReadExactOrShortAsync(stream, buffer.AsMemory(0, expectedLen), cancellationToken).ConfigureAwait(false);
                if (filled != expectedLen)
                {
                    return new SnapshotCodecError("Snapshot file size changed while diffing blocks.");
                }

                var chunk = buffer.AsSpan(0, filled);
                if (blockIndex == 0 && !chunk[..SnapshotStreamCodec.MagicLength].SequenceEqual(SnapshotStreamCodec.SqliteMagic))
                {
                    return new SnapshotCodecError("Snapshot source is not a SQLite database.");
                }

                fullHash.AppendData(chunk);
                SHA256.HashData(chunk, blockDigest);
                var shortHash = blockDigest.AsSpan(0, SnapshotBlockIndex.HashBytes);
                shortHash.CopyTo(hashes.AsSpan(blockIndex * SnapshotBlockIndex.HashBytes, SnapshotBlockIndex.HashBytes));

                var parentHasBlock = blockIndex < parentIndex.BlockCount;
                var parentLen = parentHasBlock
                    ? (blockIndex == parentIndex.BlockCount - 1 ? parentLastBlockLen : blockSize)
                    : -1;
                if (!parentHasBlock || parentLen != filled || !shortHash.SequenceEqual(parentIndex.BlockHash(blockIndex)))
                {
                    changedIndices.Add(blockIndex);
                    changedBytes += filled;
                }
            }

            Span<byte> fullDigest = stackalloc byte[SHA256.HashSizeInBytes];
            fullHash.GetHashAndReset(fullDigest);
            rawSha = Convert.ToHexStringLower(fullDigest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SnapshotCodecError(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var currentIndex = new SnapshotBlockIndex(blockSize, rawBytes, blockCount, rawSha, hashes);
        var maxChangedBytes = (long)(rawBytes * maxDeltaRatio);
        if (changedBytes > maxChangedBytes && changedIndices.Count > 0)
        {
            return new DeltaFallbackRequired(
                "Changed blocks exceed incremental delta ratio threshold.",
                rawBytes,
                changedBytes,
                rawSha,
                currentIndex);
        }

        Directory.CreateDirectory(workDirectory);
        var tempDeltaPath = Path.Combine(workDirectory, $"{Ulid.NewUlid(timeProvider.GetUtcNow())}.delta.zst");
        try
        {
            var compressedBytes = await WriteCompressedDeltaAsync(
                rawPath,
                tempDeltaPath,
                blockSize,
                rawBytes,
                parentIndex.RawBytes,
                parentIndex.RawSha256,
                rawSha,
                changedIndices,
                maxCompressedBytes,
                maxTargetCompressedBytes,
                cancellationToken).ConfigureAwait(false);
            if (compressedBytes < 0)
            {
                return StorageError.TooLarge(maxCompressedBytes);
            }

            if (maxTargetCompressedBytes is { } targetCap && compressedBytes >= targetCap)
            {
                return new DeltaFallbackRequired(
                    "Compressed delta is not smaller than full backup threshold.",
                    rawBytes,
                    changedBytes,
                    rawSha,
                    currentIndex);
            }

            var uploaded = await store.PutFileAsync(
                deltaKey,
                tempDeltaPath,
                new ObjectPutOptions(
                    ContentType: DeltaContentType,
                    ContentLength: compressedBytes,
                    MaxBytes: maxCompressedBytes,
                    SkipSidecar: true),
                cancellationToken).ConfigureAwait(false);
            return uploaded switch
            {
                ObjectPutResult ok => new UploadedDeltaInfo(
                    ok.Key,
                    ok.ETag,
                    rawBytes,
                    ok.SizeBytes,
                    changedBytes,
                    changedIndices.Count,
                    rawSha,
                    ok.Sha256,
                    currentIndex),
                StorageError error => error,
            };
        }
        catch (StorageLimitExceededException ex)
        {
            return StorageError.TooLarge(ex.MaxBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException)
        {
            return new SnapshotCodecError(ex.Message);
        }
        finally
        {
            StorageStreams.DeleteQuietly(tempDeltaPath);
        }
    }

    public static async ValueTask<ApplyDeltaOutcome> DownloadAndApplyDeltaAsync(
        ObjectStoreClient store,
        string deltaKey,
        string targetRawPath,
        string expectedParentSha256,
        long expectedParentRawBytes,
        string? expectedTargetSha256,
        long expectedTargetRawBytes,
        string? expectedCompressedSha256,
        long expectedCompressedBytes,
        long maxRawBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(deltaKey);
        ArgumentException.ThrowIfNullOrEmpty(targetRawPath);
        ArgumentException.ThrowIfNullOrEmpty(expectedParentSha256);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedCompressedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRawBytes);

        var opened = await store.OpenReadAsync(
            deltaKey,
            new ObjectGetOptions(MaxBytes: expectedCompressedBytes, SkipSidecar: true),
            cancellationToken).ConfigureAwait(false);
        var reader = opened switch
        {
            ObjectStreamReader ok => ok,
            ObjectNotFound => null,
            ObjectNotModified => null,
            ObjectPreconditionFailed => null,
            ObjectRangeNotSatisfiable => null,
            StorageError => null,
        };
        if (reader is null)
        {
            return opened switch
            {
                ObjectStreamReader => StorageError.MalformedResponse(0, "Delta stream open failed."),
                ObjectNotFound nf => new SnapshotNotFound(nf.Key),
                ObjectNotModified nm => StorageError.MalformedResponse(304, $"Unexpected NotModified for '{nm.Key}'."),
                ObjectPreconditionFailed pf => StorageError.MalformedResponse(412, $"Unexpected PreconditionFailed for '{pf.Key}'."),
                ObjectRangeNotSatisfiable rns => StorageError.MalformedResponse(416, $"Unexpected RangeNotSatisfiable for '{rns.Key}'."),
                StorageError err => err,
            };
        }

        await using (reader)
        {
            try
            {
                await using var hashing = new HashingReadStream(reader.Content, expectedCompressedBytes, leaveOpen: true);
                await using var decompressor = SnapshotStreamCodec.CreateBoundedDecompressionStream(hashing, StorageStreams.BufferBytes, leaveOpen: true);

                var headerOutcome = await ReadDeltaHeaderAsync(decompressor, maxRawBytes, cancellationToken).ConfigureAwait(false);
                if (headerOutcome is SnapshotCorrupt badHeader)
                {
                    return badHeader;
                }

                var header = headerOutcome switch
                {
                    DeltaHeader h => h,
                    SnapshotCorrupt => default,
                };
                if (header.ParentRawBytes != expectedParentRawBytes
                    || !string.Equals(header.ParentRawSha256, expectedParentSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new SnapshotCorrupt("Delta parent checksum or size does not match the ancestor snapshot.");
                }

                if (expectedTargetRawBytes > 0 && header.TargetRawBytes != expectedTargetRawBytes)
                {
                    return new SnapshotCorrupt($"Delta target size {header.TargetRawBytes.ToString(CultureInfo.InvariantCulture)} does not match expected {expectedTargetRawBytes.ToString(CultureInfo.InvariantCulture)}.");
                }

                if (!string.IsNullOrEmpty(expectedTargetSha256)
                    && !string.Equals(header.TargetRawSha256, expectedTargetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new SnapshotCorrupt("Delta target checksum does not match recorded backup checksum.");
                }

                var targetBlocks = SnapshotBlockIndex.ExpectedBlockCount(header.TargetRawBytes, header.BlockSize);
                var blockBuffer = ArrayPool<byte>.Shared.Rent(header.BlockSize);
                var recordHeader = new byte[8];
                try
                {
                    await using var target = new FileStream(
                        targetRawPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        StorageStreams.BufferBytes,
                        FileOptions.Asynchronous);
                    target.SetLength(header.TargetRawBytes);
                    var previousIndex = -1;
                    for (var i = 0; i < header.ChangedBlockCount; i++)
                    {
                        if (await ReadExactOrShortAsync(decompressor, recordHeader, cancellationToken).ConfigureAwait(false) != 8)
                        {
                            return new SnapshotCorrupt("Delta stream ended before reading block header.");
                        }

                        var blockIndex = BinaryPrimitives.ReadInt32LittleEndian(recordHeader.AsSpan(0, 4));
                        var blockLen = BinaryPrimitives.ReadInt32LittleEndian(recordHeader.AsSpan(4, 4));
                        if (blockIndex <= previousIndex || blockIndex < 0 || blockIndex >= targetBlocks)
                        {
                            return new SnapshotCorrupt("Delta block index is out of order or out of range.");
                        }

                        var expectedLen = SnapshotBlockIndex.ExpectedBlockLength(header.TargetRawBytes, header.BlockSize, blockIndex);
                        if (blockLen != expectedLen)
                        {
                            return new SnapshotCorrupt("Delta block length does not match target geometry.");
                        }

                        if (await ReadExactOrShortAsync(decompressor, blockBuffer.AsMemory(0, blockLen), cancellationToken).ConfigureAwait(false) != blockLen)
                        {
                            return new SnapshotCorrupt("Delta stream ended before reading block payload.");
                        }

                        target.Seek((long)blockIndex * header.BlockSize, SeekOrigin.Begin);
                        await target.WriteAsync(blockBuffer.AsMemory(0, blockLen), cancellationToken).ConfigureAwait(false);
                        previousIndex = blockIndex;
                    }

                    var trailing = new byte[1];
                    if (await decompressor.ReadAsync(trailing, cancellationToken).ConfigureAwait(false) != 0)
                    {
                        return new SnapshotCorrupt("Delta stream contains unexpected trailing data.");
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(blockBuffer);
                }

                var compressedBytes = hashing.BytesRead;
                if (compressedBytes != expectedCompressedBytes)
                {
                    return new SnapshotCorrupt($"Delta object is {compressedBytes.ToString(CultureInfo.InvariantCulture)} bytes; expected {expectedCompressedBytes.ToString(CultureInfo.InvariantCulture)}.");
                }

                var compressedSha = hashing.HashHex();
                if (!string.IsNullOrEmpty(expectedCompressedSha256)
                    && !string.Equals(compressedSha, expectedCompressedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new SnapshotCorrupt($"Delta SHA-256 {compressedSha} does not match expected {expectedCompressedSha256}.");
                }

                return new AppliedDeltaInfo(
                    header.TargetRawBytes,
                    compressedBytes,
                    header.ChangedBlockCount,
                    header.TargetRawSha256,
                    compressedSha);
            }
            catch (StorageLimitExceededException ex)
            {
                return StorageError.TooLarge(ex.MaxBytes);
            }
            catch (StorageTimeoutException ex)
            {
                return StorageError.Timeout(ex.Limit);
            }
            catch (Exception ex) when (ex is ZstdException or InvalidDataException or EndOfStreamException)
            {
                return new SnapshotCorrupt(ex.Message);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
            {
                return StorageError.Transport(ex.Message);
            }
        }
    }

    private static async ValueTask<long> WriteCompressedDeltaAsync(
        string rawPath,
        string tempDeltaPath,
        int blockSize,
        long targetRawBytes,
        long parentRawBytes,
        string parentRawSha256,
        string targetRawSha256,
        List<int> changedIndices,
        long maxCompressedBytes,
        long? maxTargetCompressedBytes,
        CancellationToken cancellationToken)
    {
        var header = BuildDeltaHeader(blockSize, targetRawBytes, parentRawBytes, parentRawSha256, targetRawSha256, changedIndices.Count);
        const int recordPrefix = 8;
        var blockBuffer = ArrayPool<byte>.Shared.Rent(blockSize + recordPrefix);
        try
        {
            using var sourceHandle = File.OpenHandle(rawPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
            await using var output = new FileStream(
                tempDeltaPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (var compressor = new CompressionStream(output, SnapshotStreamCodec.Level, StorageStreams.BufferBytes, leaveOpen: true))
            {
                await compressor.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < changedIndices.Count; i++)
                {
                    var blockIndex = changedIndices[i];
                    var expectedLen = SnapshotBlockIndex.ExpectedBlockLength(targetRawBytes, blockSize, blockIndex);
                    var offset = (long)blockIndex * blockSize;
                    var totalRead = 0;
                    while (totalRead < expectedLen)
                    {
                        var read = RandomAccess.Read(sourceHandle, blockBuffer.AsSpan(recordPrefix + totalRead, expectedLen - totalRead), offset + totalRead);
                        if (read == 0)
                        {
                            throw new IOException("Snapshot source ended unexpectedly while building delta.");
                        }

                        totalRead += read;
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(blockBuffer.AsSpan(0, 4), blockIndex);
                    BinaryPrimitives.WriteInt32LittleEndian(blockBuffer.AsSpan(4, 4), expectedLen);
                    await compressor.WriteAsync(blockBuffer.AsMemory(0, recordPrefix + expectedLen), cancellationToken).ConfigureAwait(false);
                    var written = output.Position;
                    if (written > maxCompressedBytes)
                    {
                        return -1;
                    }

                    if (maxTargetCompressedBytes is { } target && written >= target)
                    {
                        return written;
                    }
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return output.Length > maxCompressedBytes ? -1 : output.Length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blockBuffer);
        }
    }

    private static byte[] BuildDeltaHeader(
        int blockSize,
        long targetRawBytes,
        long parentRawBytes,
        string parentRawSha256,
        string targetRawSha256,
        int changedBlockCount)
    {
        var header = new byte[DeltaHeaderBytes];
        DeltaMagic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), blockSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12, 8), targetRawBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(20, 8), parentRawBytes);
        Convert.FromHexString(parentRawSha256).CopyTo(header.AsSpan(28, 32));
        Convert.FromHexString(targetRawSha256).CopyTo(header.AsSpan(60, 32));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(92, 4), changedBlockCount);
        return header;
    }

    private readonly record struct DeltaHeader(
        int BlockSize,
        long TargetRawBytes,
        long ParentRawBytes,
        string ParentRawSha256,
        string TargetRawSha256,
        int ChangedBlockCount);

    private readonly union ReadDeltaHeaderOutcome(DeltaHeader, SnapshotCorrupt);

    private static async ValueTask<ReadDeltaHeaderOutcome> ReadDeltaHeaderAsync(
        Stream decompressor,
        long maxRawBytes,
        CancellationToken cancellationToken)
    {
        var header = new byte[DeltaHeaderBytes];
        if (await ReadExactOrShortAsync(decompressor, header, cancellationToken).ConfigureAwait(false) != DeltaHeaderBytes)
        {
            return new SnapshotCorrupt("Delta snapshot header is truncated.");
        }

        if (!header.AsSpan(0, 8).SequenceEqual(DeltaMagic))
        {
            return new SnapshotCorrupt("Delta snapshot has invalid magic header.");
        }

        var blockSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8, 4));
        var targetRawBytes = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(12, 8));
        var parentRawBytes = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(20, 8));
        var parentSha = Convert.ToHexStringLower(header.AsSpan(28, 32));
        var targetSha = Convert.ToHexStringLower(header.AsSpan(60, 32));
        var changedCount = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(92, 4));
        if (!SnapshotBlockIndex.IsValidBlockSize(blockSize)
            || targetRawBytes < SnapshotStreamCodec.MagicLength
            || targetRawBytes > maxRawBytes
            || parentRawBytes < SnapshotStreamCodec.MagicLength
            || changedCount < 0)
        {
            return new SnapshotCorrupt("Delta snapshot header values are out of range.");
        }

        var targetBlocks = (targetRawBytes + blockSize - 1) / blockSize;
        if (targetBlocks > SnapshotBlockIndex.MaxBlocks || changedCount > targetBlocks)
        {
            return new SnapshotCorrupt("Delta snapshot block count exceeds bounds.");
        }

        return new DeltaHeader(blockSize, targetRawBytes, parentRawBytes, parentSha, targetSha, changedCount);
    }
}
