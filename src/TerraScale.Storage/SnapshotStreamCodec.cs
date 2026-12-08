using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipelines;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Storage;

public readonly record struct UploadedSnapshotInfo(
    string Key,
    string ETag,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    string CompressedSha256,
    uint? Crc32C);

public readonly record struct DecompressedSnapshotInfo(
    string Path,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    string CompressedSha256);

public readonly record struct SnapshotNotFound(string Key);

public readonly record struct SnapshotCodecError(string Reason);

public readonly record struct SnapshotCorrupt(string Reason);

public readonly union UploadSnapshotOutcome(UploadedSnapshotInfo, SnapshotCodecError, StorageError);

public readonly union DownloadSnapshotOutcome(DecompressedSnapshotInfo, SnapshotNotFound, SnapshotCorrupt, StorageError);

public sealed class SnapshotStreamCodec
{
    public const int Level = 1;

    public const int MagicLength = 16;

    public const int MaxWindowLog = 27;

    private const int BufferBytes = StorageStreams.BufferBytes;

    private const int PipePauseBytes = 4 * BufferBytes;

    private const long SmallSnapshotFastPathBytes = 4L * 1024 * 1024;

    private static readonly int MaxPooledCompressors = Math.Max(2, Environment.ProcessorCount);
    private static readonly ConcurrentBag<Compressor> CompressorPool = [];
    private static int _pooledCompressors;

    private readonly TimeProvider _timeProvider;

    public SnapshotStreamCodec(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public static ReadOnlySpan<byte> SqliteMagic => "SQLite format 3\0"u8;

    public static DecompressionStream CreateBoundedDecompressionStream(Stream input, int bufferBytes, bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(input);
        var stream = new DecompressionStream(input, bufferBytes, checkEndOfStream: true, leaveOpen: leaveOpen);
        stream.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, MaxWindowLog);
        return stream;
    }

    public static async ValueTask<UploadSnapshotOutcome> CompressAndUploadAsync(
        ObjectStoreClient store,
        string key,
        string rawPath,
        ObjectPutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(rawPath);
        var info = new FileInfo(rawPath);
        if (!info.Exists)
        {
            return new SnapshotCodecError($"Snapshot source '{rawPath}' does not exist.");
        }

        if (info.Length <= SmallSnapshotFastPathBytes)
        {
            return await CompressAndUploadSmallAsync(store, key, rawPath, options ?? ObjectPutOptions.Default, cancellationToken)
                .ConfigureAwait(false);
        }

        var putOptions = (options ?? ObjectPutOptions.Default) with { ContentLength = null };
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: PipePauseBytes,
            resumeWriterThreshold: PipePauseBytes / 2,
            useSynchronizationContext: false));
        var producerTask = Task.Run(
            () => ProduceCompressedAsync(rawPath, pipe.Writer, linkedCts),
            CancellationToken.None);

        ObjectPutOutcome putOutcome;
        try
        {
            await using var compressed = pipe.Reader.AsStream(leaveOpen: true);
            putOutcome = await store.PutStreamAsync(key, compressed, putOptions, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            putOutcome = StorageError.Transport("Compressed snapshot stream aborted.");
        }
        finally
        {
            if (!producerTask.IsCompleted)
            {
                await linkedCts.CancelAsync().ConfigureAwait(false);
            }

            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
        }

        var produced = await producerTask.ConfigureAwait(false);
        if (produced.Error is { } codecError)
        {
            return codecError;
        }

        return putOutcome switch
        {
            ObjectPutResult ok => new UploadedSnapshotInfo(
                ok.Key,
                ok.ETag,
                produced.RawBytes,
                ok.SizeBytes,
                produced.RawSha256,
                ok.Sha256,
                ok.Crc32C),
            StorageError err => err,
        };
    }

    private static async ValueTask<UploadSnapshotOutcome> CompressAndUploadSmallAsync(
        ObjectStoreClient store,
        string key,
        string rawPath,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        byte[] rawBytes;
        try
        {
            rawBytes = await File.ReadAllBytesAsync(rawPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SnapshotCodecError(ex.Message);
        }

        if (rawBytes.Length < MagicLength)
        {
            return new SnapshotCodecError("Snapshot source is shorter than the SQLite header.");
        }

        if (!rawBytes.AsSpan(0, MagicLength).SequenceEqual(SqliteMagic))
        {
            return new SnapshotCodecError("Snapshot source is not a SQLite database.");
        }

        var rawSha = SigV4Signer.HexSha256(rawBytes);
        var maxCompressed = Compressor.GetCompressBound(rawBytes.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxCompressed);
        try
        {
            int compressedLength;
            var compressor = RentCompressor();
            try
            {
                compressedLength = compressor.Wrap(rawBytes, rented);
            }
            catch (ZstdException ex)
            {
                return new SnapshotCodecError(ex.Message);
            }
            finally
            {
                ReturnCompressor(compressor);
            }

            var putOutcome = await store.PutBytesAsync(
                key,
                rented.AsMemory(0, compressedLength),
                options with { ContentLength = compressedLength },
                cancellationToken).ConfigureAwait(false);
            return putOutcome switch
            {
                ObjectPutResult ok => new UploadedSnapshotInfo(
                    ok.Key,
                    ok.ETag,
                    rawBytes.Length,
                    ok.SizeBytes,
                    rawSha,
                    ok.Sha256,
                    ok.Crc32C),
                StorageError err => err,
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public async ValueTask<DownloadSnapshotOutcome> DownloadAndDecompressAsync(
        ObjectStoreClient store,
        string key,
        string destPath,
        string? expectedRawSha256,
        string? expectedCompressedSha256,
        long maxRawBytes,
        long maxCompressedBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(destPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRawBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCompressedBytes);

        var streamOutcome = await store.OpenReadAsync(
            key,
            new ObjectGetOptions(MaxBytes: maxCompressedBytes, SkipSidecar: true),
            cancellationToken).ConfigureAwait(false);

        var reader = streamOutcome switch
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
            return streamOutcome switch
            {
                ObjectStreamReader => StorageError.MalformedResponse(0, "Stream open failed."),
                ObjectNotFound nf => new SnapshotNotFound(nf.Key),
                ObjectNotModified nm => StorageError.MalformedResponse(304, $"Unexpected NotModified for '{nm.Key}'."),
                ObjectPreconditionFailed pf => StorageError.MalformedResponse(412, $"Unexpected PreconditionFailed for '{pf.Key}'."),
                ObjectRangeNotSatisfiable rns => StorageError.MalformedResponse(416, $"Unexpected RangeNotSatisfiable for '{rns.Key}'."),
                StorageError err => err,
            };
        }

        var destination = Path.GetFullPath(destPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        await using (reader)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
                long rawBytes = 0;
                long compressedBytes;
                string rawSha;
                string compressedSha;
                await using (var hashingCompressed = new HashingReadStream(reader.Content, maxCompressedBytes, leaveOpen: true))
                await using (var decompressor = CreateBoundedDecompressionStream(hashingCompressed, BufferBytes, leaveOpen: true))
                await using (var output = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    BufferBytes,
                    useAsync: true))
                using (var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    int read;
                    while ((read = await decompressor.ReadAsync(rented.AsMemory(0, BufferBytes), cancellationToken)
                        .ConfigureAwait(false)) > 0)
                    {
                        if (read > maxRawBytes - rawBytes)
                        {
                            return new SnapshotCorrupt(
                                $"Decompressed snapshot exceeds the {maxRawBytes.ToString(CultureInfo.InvariantCulture)}-byte limit.");
                        }

                        if (rawBytes < MagicLength && !MagicPrefixMatches(rented.AsSpan(0, read), rawBytes))
                        {
                            return new SnapshotCorrupt("Decompressed snapshot is missing the SQLite header.");
                        }

                        rawHash.AppendData(rented, 0, read);
                        await output.WriteAsync(rented.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        rawBytes += read;
                    }

                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                    rawSha = Convert.ToHexStringLower(rawHash.GetCurrentHash());
                    compressedBytes = hashingCompressed.BytesRead;
                    compressedSha = hashingCompressed.HashHex();
                }

                if (rawBytes < MagicLength)
                {
                    return new SnapshotCorrupt("Decompressed snapshot is shorter than the SQLite header.");
                }

                if (!string.IsNullOrEmpty(expectedCompressedSha256)
                    && !string.Equals(compressedSha, expectedCompressedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new SnapshotCorrupt(
                        $"Compressed snapshot SHA-256 {compressedSha} does not match expected {expectedCompressedSha256}.");
                }

                if (!string.IsNullOrEmpty(expectedRawSha256)
                    && !string.Equals(rawSha, expectedRawSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new SnapshotCorrupt(
                        $"Decompressed snapshot SHA-256 {rawSha} does not match expected {expectedRawSha256}.");
                }

                DurableFiles.Commit(tempPath, destination);
                return new DecompressedSnapshotInfo(destination, rawBytes, compressedBytes, rawSha, compressedSha);
            }
            catch (StorageLimitExceededException ex)
            {
                return StorageError.TooLarge(ex.MaxBytes);
            }
            catch (StorageTimeoutException ex)
            {
                return StorageError.Timeout(ex.Limit);
            }
            catch (Exception ex) when (ex is ZstdException or InvalidDataException)
            {
                return new SnapshotCorrupt(ex.Message);
            }
            catch (EndOfStreamException ex)
            {
                return new SnapshotCorrupt(ex.Message);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
            {
                return StorageError.Transport(ex.Message);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
                StorageStreams.DeleteQuietly(tempPath);
            }
        }
    }

    private static async Task<ProducerResult> ProduceCompressedAsync(
        string rawPath,
        PipeWriter writer,
        CancellationTokenSource linkedCts)
    {
        var token = linkedCts.Token;
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            long rawBytes = 0;
            await using var input = new FileStream(
                rawPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = writer.AsStream(leaveOpen: true);
            using var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var foreign = false;
            await using (var compressor = new CompressionStream(output, Level, BufferBytes, leaveOpen: true))
            {
                int read;
                while ((read = await input.ReadAsync(rented.AsMemory(0, BufferBytes), token).ConfigureAwait(false)) > 0)
                {
                    if (rawBytes < MagicLength && !MagicPrefixMatches(rented.AsSpan(0, read), rawBytes))
                    {
                        foreign = true;
                        break;
                    }

                    rawHash.AppendData(rented, 0, read);
                    await compressor.WriteAsync(rented.AsMemory(0, read), token).ConfigureAwait(false);
                    rawBytes += read;
                }
            }

            if (foreign)
            {
                return await FailProducerAsync(writer, linkedCts, "Snapshot source is not a SQLite database.").ConfigureAwait(false);
            }

            if (rawBytes < MagicLength)
            {
                return await FailProducerAsync(writer, linkedCts, "Snapshot source is shorter than the SQLite header.").ConfigureAwait(false);
            }

            await output.FlushAsync(token).ConfigureAwait(false);
            await writer.CompleteAsync().ConfigureAwait(false);
            return new ProducerResult(rawBytes, Convert.ToHexStringLower(rawHash.GetCurrentHash()), null);
        }
        catch (OperationCanceledException ex)
        {
            await writer.CompleteAsync(ex).ConfigureAwait(false);
            return new ProducerResult(0, string.Empty, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or InvalidDataException)
        {
            return await FailProducerAsync(writer, linkedCts, ex.Message).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async ValueTask<ProducerResult> FailProducerAsync(PipeWriter writer, CancellationTokenSource linkedCts, string reason)
    {
        await linkedCts.CancelAsync().ConfigureAwait(false);
        await writer.CompleteAsync(new IOException(reason)).ConfigureAwait(false);
        return new ProducerResult(0, string.Empty, new SnapshotCodecError(reason));
    }

    private static Compressor RentCompressor()
    {
        if (CompressorPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledCompressors);
            return pooled;
        }

        return new Compressor(Level);
    }

    private static void ReturnCompressor(Compressor compressor)
    {
        if (Interlocked.Increment(ref _pooledCompressors) <= MaxPooledCompressors)
        {
            CompressorPool.Add(compressor);
            return;
        }

        Interlocked.Decrement(ref _pooledCompressors);
        compressor.Dispose();
    }

    private static bool MagicPrefixMatches(ReadOnlySpan<byte> chunk, long offset)
    {
        var start = (int)offset;
        var length = Math.Min(MagicLength - start, chunk.Length);
        return chunk[..length].SequenceEqual(SqliteMagic.Slice(start, length));
    }

    private readonly record struct ProducerResult(long RawBytes, string RawSha256, SnapshotCodecError? Error);
}
