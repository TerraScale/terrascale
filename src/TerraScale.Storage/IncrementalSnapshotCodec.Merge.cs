using System.Buffers;
using System.Buffers.Binary;
using ZstdSharp;

namespace TerraScale.Storage;

public static partial class IncrementalSnapshotCodec
{
    public static async ValueTask<MergeDeltaOutcome> MergeDeltasAndUploadAsync(
        ObjectStoreClient store,
        string firstDeltaKey,
        long firstCompressedBytes,
        string? firstCompressedSha256,
        string secondDeltaKey,
        long secondCompressedBytes,
        string? secondCompressedSha256,
        string mergedDeltaKey,
        double maxDeltaRatio,
        long maxRawBytes,
        long maxCompressedBytes,
        string workDirectory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(firstDeltaKey);
        ArgumentException.ThrowIfNullOrEmpty(secondDeltaKey);
        ArgumentException.ThrowIfNullOrEmpty(mergedDeltaKey);
        ArgumentException.ThrowIfNullOrEmpty(workDirectory);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var firstOpened = await OpenDeltaStreamAsync(store, firstDeltaKey, firstCompressedBytes, cancellationToken).ConfigureAwait(false);
        if (firstOpened is not ObjectStreamReader firstReader)
        {
            return MapMergeOpenFailure(firstOpened);
        }

        await using (firstReader)
        {
            var secondOpened = await OpenDeltaStreamAsync(store, secondDeltaKey, secondCompressedBytes, cancellationToken).ConfigureAwait(false);
            if (secondOpened is not ObjectStreamReader secondReader)
            {
                return MapMergeOpenFailure(secondOpened);
            }

            await using (secondReader)
            {
                Directory.CreateDirectory(workDirectory);
                var rawMergedPath = Path.Combine(workDirectory, $"{Ulid.NewUlid(timeProvider.GetUtcNow())}.merge.tmp");
                var compressedPath = Path.Combine(workDirectory, $"{Ulid.NewUlid(timeProvider.GetUtcNow())}.delta.zst");
                try
                {
                    await using var firstHash = new HashingReadStream(firstReader.Content, firstCompressedBytes, leaveOpen: true);
                    await using var firstDec = SnapshotStreamCodec.CreateBoundedDecompressionStream(firstHash, StorageStreams.BufferBytes, leaveOpen: true);
                    await using var secondHash = new HashingReadStream(secondReader.Content, secondCompressedBytes, leaveOpen: true);
                    await using var secondDec = SnapshotStreamCodec.CreateBoundedDecompressionStream(secondHash, StorageStreams.BufferBytes, leaveOpen: true);

                    var firstHeaderOutcome = await ReadDeltaHeaderAsync(firstDec, maxRawBytes, cancellationToken).ConfigureAwait(false);
                    if (firstHeaderOutcome is SnapshotCorrupt badFirst)
                    {
                        return badFirst;
                    }

                    var secondHeaderOutcome = await ReadDeltaHeaderAsync(secondDec, maxRawBytes, cancellationToken).ConfigureAwait(false);
                    if (secondHeaderOutcome is SnapshotCorrupt badSecond)
                    {
                        return badSecond;
                    }

                    var firstHeader = firstHeaderOutcome switch { DeltaHeader h => h, SnapshotCorrupt => default };
                    var secondHeader = secondHeaderOutcome switch { DeltaHeader h => h, SnapshotCorrupt => default };
                    if (firstHeader.BlockSize != secondHeader.BlockSize)
                    {
                        return new MergeFallbackRequired("Deltas use different block sizes.");
                    }

                    if (firstHeader.TargetRawBytes != secondHeader.ParentRawBytes
                        || !string.Equals(firstHeader.TargetRawSha256, secondHeader.ParentRawSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new SnapshotCorrupt("Consecutive deltas do not form a valid chain.");
                    }

                    var targetBlockCount = SnapshotBlockIndex.ExpectedBlockCount(secondHeader.TargetRawBytes, secondHeader.BlockSize);
                    var maxChangedBytes = (long)(secondHeader.TargetRawBytes * maxDeltaRatio);
                    var mergedResult = await MergeBlockStreamsAsync(
                        firstDec,
                        firstHeader,
                        secondDec,
                        secondHeader,
                        targetBlockCount,
                        maxChangedBytes,
                        rawMergedPath,
                        cancellationToken).ConfigureAwait(false);
                    if (mergedResult is SnapshotCorrupt mergeCorrupt)
                    {
                        return mergeCorrupt;
                    }

                    if (mergedResult is MergeFallbackRequired fallback)
                    {
                        return fallback;
                    }

                    var stats = mergedResult switch
                    {
                        MergedStreamStats s => s,
                        MergeFallbackRequired => default,
                        SnapshotCorrupt => default,
                    };

                    if (firstHash.BytesRead != firstCompressedBytes
                        || (!string.IsNullOrEmpty(firstCompressedSha256)
                            && !string.Equals(firstHash.HashHex(), firstCompressedSha256, StringComparison.OrdinalIgnoreCase)))
                    {
                        return new SnapshotCorrupt("Parent delta failed checksum verification during merge.");
                    }

                    if (secondHash.BytesRead != secondCompressedBytes
                        || (!string.IsNullOrEmpty(secondCompressedSha256)
                            && !string.Equals(secondHash.HashHex(), secondCompressedSha256, StringComparison.OrdinalIgnoreCase)))
                    {
                        return new SnapshotCorrupt("Child delta failed checksum verification during merge.");
                    }

                    var compressedLen = await CompressMergedPayloadAsync(
                        rawMergedPath,
                        compressedPath,
                        secondHeader.BlockSize,
                        secondHeader.TargetRawBytes,
                        firstHeader.ParentRawBytes,
                        firstHeader.ParentRawSha256,
                        secondHeader.TargetRawSha256,
                        stats.ChangedBlocks,
                        maxCompressedBytes,
                        cancellationToken).ConfigureAwait(false);
                    if (compressedLen < 0)
                    {
                        return new MergeFallbackRequired("Merged delta exceeds maximum backup size.");
                    }

                    var uploaded = await store.PutFileAsync(
                        mergedDeltaKey,
                        compressedPath,
                        new ObjectPutOptions(
                            ContentType: DeltaContentType,
                            ContentLength: compressedLen,
                            MaxBytes: maxCompressedBytes,
                            SkipSidecar: true),
                        cancellationToken).ConfigureAwait(false);
                    return uploaded switch
                    {
                        ObjectPutResult ok => new MergedDeltaInfo(
                            ok.Key,
                            ok.ETag,
                            secondHeader.TargetRawBytes,
                            ok.SizeBytes,
                            stats.ChangedBytes,
                            stats.ChangedBlocks,
                            secondHeader.TargetRawSha256,
                            ok.Sha256),
                        StorageError error => error,
                    };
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
                finally
                {
                    StorageStreams.DeleteQuietly(rawMergedPath);
                    StorageStreams.DeleteQuietly(compressedPath);
                }
            }
        }
    }

    private static ValueTask<ObjectStreamOutcome> OpenDeltaStreamAsync(
        ObjectStoreClient store,
        string key,
        long maxBytes,
        CancellationToken cancellationToken) =>
        store.OpenReadAsync(key, new ObjectGetOptions(MaxBytes: maxBytes, SkipSidecar: true), cancellationToken);

    private static MergeDeltaOutcome MapMergeOpenFailure(ObjectStreamOutcome opened) => opened switch
    {
        ObjectStreamReader => StorageError.MalformedResponse(0, "Delta stream open failed."),
        ObjectNotFound nf => new SnapshotNotFound(nf.Key),
        ObjectNotModified nm => StorageError.MalformedResponse(304, $"Unexpected NotModified for '{nm.Key}'."),
        ObjectPreconditionFailed pf => StorageError.MalformedResponse(412, $"Unexpected PreconditionFailed for '{pf.Key}'."),
        ObjectRangeNotSatisfiable rns => StorageError.MalformedResponse(416, $"Unexpected RangeNotSatisfiable for '{rns.Key}'."),
        StorageError err => err,
    };

    private readonly record struct MergedStreamStats(int ChangedBlocks, long ChangedBytes);

    private readonly union MergeStreamOutcome(MergedStreamStats, MergeFallbackRequired, SnapshotCorrupt);

    private static async ValueTask<MergeStreamOutcome> MergeBlockStreamsAsync(
        Stream firstDec,
        DeltaHeader firstHeader,
        Stream secondDec,
        DeltaHeader secondHeader,
        int targetBlockCount,
        long maxChangedBytes,
        string rawBodyPath,
        CancellationToken cancellationToken)
    {
        var blockSize = secondHeader.BlockSize;
        var firstBlocksTotal = SnapshotBlockIndex.ExpectedBlockCount(firstHeader.TargetRawBytes, blockSize);
        var buf1 = ArrayPool<byte>.Shared.Rent(blockSize);
        var buf2 = ArrayPool<byte>.Shared.Rent(blockSize);
        var recHeader = new byte[8];
        try
        {
            await using var bodyOut = new FileStream(
                rawBodyPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var rem1 = firstHeader.ChangedBlockCount;
            var rem2 = secondHeader.ChangedBlockCount;
            var prev1 = -1;
            var prev2 = -1;
            var has1 = false;
            var has2 = false;
            int idx1 = 0, len1 = 0, idx2 = 0, len2 = 0;

            async ValueTask<string?> NextFirstAsync()
            {
                if (rem1 == 0)
                {
                    has1 = false;
                    return null;
                }

                if (await ReadExactOrShortAsync(firstDec, recHeader, cancellationToken).ConfigureAwait(false) != 8)
                {
                    return "Parent delta truncated while reading block header.";
                }

                idx1 = BinaryPrimitives.ReadInt32LittleEndian(recHeader.AsSpan(0, 4));
                len1 = BinaryPrimitives.ReadInt32LittleEndian(recHeader.AsSpan(4, 4));
                if (idx1 <= prev1 || idx1 < 0 || idx1 >= firstBlocksTotal
                    || len1 != SnapshotBlockIndex.ExpectedBlockLength(firstHeader.TargetRawBytes, blockSize, idx1))
                {
                    return "Parent delta block header is invalid.";
                }

                if (await ReadExactOrShortAsync(firstDec, buf1.AsMemory(0, len1), cancellationToken).ConfigureAwait(false) != len1)
                {
                    return "Parent delta truncated while reading block payload.";
                }

                prev1 = idx1;
                rem1--;
                has1 = true;
                return null;
            }

            async ValueTask<string?> NextSecondAsync()
            {
                if (rem2 == 0)
                {
                    has2 = false;
                    return null;
                }

                if (await ReadExactOrShortAsync(secondDec, recHeader, cancellationToken).ConfigureAwait(false) != 8)
                {
                    return "Child delta truncated while reading block header.";
                }

                idx2 = BinaryPrimitives.ReadInt32LittleEndian(recHeader.AsSpan(0, 4));
                len2 = BinaryPrimitives.ReadInt32LittleEndian(recHeader.AsSpan(4, 4));
                if (idx2 <= prev2 || idx2 < 0 || idx2 >= targetBlockCount
                    || len2 != SnapshotBlockIndex.ExpectedBlockLength(secondHeader.TargetRawBytes, blockSize, idx2))
                {
                    return "Child delta block header is invalid.";
                }

                if (await ReadExactOrShortAsync(secondDec, buf2.AsMemory(0, len2), cancellationToken).ConfigureAwait(false) != len2)
                {
                    return "Child delta truncated while reading block payload.";
                }

                prev2 = idx2;
                rem2--;
                has2 = true;
                return null;
            }

            if (await NextFirstAsync().ConfigureAwait(false) is { } err1)
            {
                return new SnapshotCorrupt(err1);
            }

            if (await NextSecondAsync().ConfigureAwait(false) is { } err2)
            {
                return new SnapshotCorrupt(err2);
            }

            var changedBlocks = 0;
            long changedBytes = 0;
            while (has1 || has2)
            {
                if (has1 && (!has2 || idx1 < idx2))
                {
                    if (idx1 < targetBlockCount)
                    {
                        var emitLen = Math.Min(len1, SnapshotBlockIndex.ExpectedBlockLength(secondHeader.TargetRawBytes, blockSize, idx1));
                        BinaryPrimitives.WriteInt32LittleEndian(recHeader.AsSpan(0, 4), idx1);
                        BinaryPrimitives.WriteInt32LittleEndian(recHeader.AsSpan(4, 4), emitLen);
                        await bodyOut.WriteAsync(recHeader, cancellationToken).ConfigureAwait(false);
                        await bodyOut.WriteAsync(buf1.AsMemory(0, emitLen), cancellationToken).ConfigureAwait(false);
                        changedBlocks++;
                        changedBytes += emitLen;
                    }

                    if (await NextFirstAsync().ConfigureAwait(false) is { } nextErr1)
                    {
                        return new SnapshotCorrupt(nextErr1);
                    }
                }
                else if (has2 && (!has1 || idx2 < idx1))
                {
                    BinaryPrimitives.WriteInt32LittleEndian(recHeader.AsSpan(0, 4), idx2);
                    BinaryPrimitives.WriteInt32LittleEndian(recHeader.AsSpan(4, 4), len2);
                    await bodyOut.WriteAsync(recHeader, cancellationToken).ConfigureAwait(false);
                    await bodyOut.WriteAsync(buf2.AsMemory(0, len2), cancellationToken).ConfigureAwait(false);
                    changedBlocks++;
                    changedBytes += len2;
                    if (await NextSecondAsync().ConfigureAwait(false) is { } nextErr2)
                    {
                        return new SnapshotCorrupt(nextErr2);
                    }
                }
                else
                {
                    BinaryPrimitives.WriteInt32LittleEndian(recHeader.AsSpan(0, 4), idx2);
                    BinaryPrimitives.WriteInt32LittleEndian(recHeader.AsSpan(4, 4), len2);
                    await bodyOut.WriteAsync(recHeader, cancellationToken).ConfigureAwait(false);
                    await bodyOut.WriteAsync(buf2.AsMemory(0, len2), cancellationToken).ConfigureAwait(false);
                    changedBlocks++;
                    changedBytes += len2;
                    if (await NextFirstAsync().ConfigureAwait(false) is { } nextErr1)
                    {
                        return new SnapshotCorrupt(nextErr1);
                    }

                    if (await NextSecondAsync().ConfigureAwait(false) is { } nextErr2)
                    {
                        return new SnapshotCorrupt(nextErr2);
                    }
                }

                if (changedBytes > maxChangedBytes && changedBlocks > 0)
                {
                    return new MergeFallbackRequired("Merged delta exceeds incremental delta ratio threshold.");
                }
            }

            var trailing = new byte[1];
            if (await firstDec.ReadAsync(trailing, cancellationToken).ConfigureAwait(false) != 0
                || await secondDec.ReadAsync(trailing, cancellationToken).ConfigureAwait(false) != 0)
            {
                return new SnapshotCorrupt("Delta stream contains unexpected trailing data.");
            }

            await bodyOut.FlushAsync(cancellationToken).ConfigureAwait(false);
            return new MergedStreamStats(changedBlocks, changedBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf1);
            ArrayPool<byte>.Shared.Return(buf2);
        }
    }

    private static async ValueTask<long> CompressMergedPayloadAsync(
        string rawBodyPath,
        string compressedPath,
        int blockSize,
        long targetRawBytes,
        long parentRawBytes,
        string parentRawSha256,
        string targetRawSha256,
        int changedBlocks,
        long maxCompressedBytes,
        CancellationToken cancellationToken)
    {
        var header = BuildDeltaHeader(blockSize, targetRawBytes, parentRawBytes, parentRawSha256, targetRawSha256, changedBlocks);
        var copyBuf = ArrayPool<byte>.Shared.Rent(StorageStreams.BufferBytes);
        try
        {
            await using var output = new FileStream(
                compressedPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (var compressor = new CompressionStream(output, SnapshotStreamCodec.FullSnapshotLevel, StorageStreams.BufferBytes, leaveOpen: true))
            {
                await compressor.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                await using var input = new FileStream(
                    rawBodyPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    StorageStreams.BufferBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                int read;
                while ((read = await input.ReadAsync(copyBuf.AsMemory(0, StorageStreams.BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await compressor.WriteAsync(copyBuf.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (output.Length > maxCompressedBytes)
                    {
                        return -1;
                    }
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return output.Length > maxCompressedBytes ? -1 : output.Length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuf);
        }
    }
}
