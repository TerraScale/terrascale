using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Channels;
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

public readonly record struct CompressedSnapshotInfo(
    string Path,
    long RawBytes,
    long CompressedBytes,
    string RawSha256,
    string CompressedSha256);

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

public readonly union CompressSnapshotOutcome(CompressedSnapshotInfo, SnapshotCodecError);

public readonly union DecompressSnapshotOutcome(DecompressedSnapshotInfo, SnapshotCorrupt);

public sealed class SnapshotStreamCodec
{
    public const int Level = 1;

    public const string CodecName = "zstd-1";

    public const int MagicLength = 16;

    public const int MaxWindowLog = 27;

    private const int BufferBytes = StorageStreams.BufferBytes;

    private const int PipeCapacity = 4;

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
        if (!File.Exists(rawPath))
        {
            return new SnapshotCodecError($"Snapshot source '{rawPath}' does not exist.");
        }

        var putOptions = (options ?? ObjectPutOptions.Default) with { ContentLength = null };
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var pipe = new BoundedPipe(linkedCts.Token);

        var producerTask = Task.Run(
            () => ProduceCompressedAsync(rawPath, pipe, linkedCts),
            CancellationToken.None);

        ObjectPutOutcome putOutcome;
        try
        {
            putOutcome = await store.PutStreamAsync(key, pipe.Reader, putOptions, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            putOutcome = StorageError.Transport("Compressed snapshot stream aborted.");
        }
        finally
        {
            if (!producerTask.IsCompleted)
            {
                linkedCts.Cancel();
                pipe.Abort();
            }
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
                produced.CompressedBytes,
                produced.RawSha256,
                produced.CompressedSha256,
                ok.Crc32C),
            StorageError err => err,
        };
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
            new ObjectGetOptions(MaxBytes: maxCompressedBytes),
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

                File.Move(tempPath, destination, overwrite: true);
                return new DecompressedSnapshotInfo(destination, rawBytes, compressedBytes, rawSha, compressedSha);
            }
            catch (StorageLimitExceededException ex)
            {
                return StorageError.TooLarge(ex.MaxBytes);
            }
            catch (TimeoutException ex)
            {
                return new StorageError(0, StorageError.TimeoutCode, ex.Message);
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

    public async ValueTask<CompressSnapshotOutcome> CompressFileAsync(
        string rawPath,
        string zstPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawPath);
        ArgumentException.ThrowIfNullOrEmpty(zstPath);
        var destination = Path.GetFullPath(zstPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            if (!File.Exists(rawPath))
            {
                return new SnapshotCodecError($"Snapshot source '{rawPath}' does not exist.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            long rawBytes = 0;
            long compressedBytes;
            string rawSha;
            string compressedSha;
            await using (var input = new FileStream(rawPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
            await using (var hashingOutput = new HashingWriteStream(output, leaveOpen: true))
            using (var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var compressor = new CompressionStream(hashingOutput, Level, BufferBytes, leaveOpen: true))
                {
                    int read;
                    while ((read = await input.ReadAsync(rented.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        if (rawBytes < MagicLength && !MagicPrefixMatches(rented.AsSpan(0, read), rawBytes))
                        {
                            return new SnapshotCodecError("Snapshot source is not a SQLite database.");
                        }

                        rawHash.AppendData(rented, 0, read);
                        await compressor.WriteAsync(rented.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        rawBytes += read;
                    }
                }

                if (rawBytes < MagicLength)
                {
                    return new SnapshotCodecError("Snapshot source is shorter than the SQLite header.");
                }

                await hashingOutput.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                compressedBytes = hashingOutput.BytesWritten;
                compressedSha = hashingOutput.HashHex();
                rawSha = Convert.ToHexStringLower(rawHash.GetCurrentHash());
            }

            File.Move(tempPath, destination, overwrite: true);
            return new CompressedSnapshotInfo(destination, rawBytes, compressedBytes, rawSha, compressedSha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException)
        {
            return new SnapshotCodecError(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            StorageStreams.DeleteQuietly(tempPath);
        }
    }

    public async ValueTask<DecompressSnapshotOutcome> DecompressAndVerifyAsync(
        string zstPath,
        string destPath,
        string? expectedRawSha256,
        long maxRawBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(zstPath);
        ArgumentException.ThrowIfNullOrEmpty(destPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRawBytes);
        var destination = Path.GetFullPath(destPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            if (!File.Exists(zstPath))
            {
                return new SnapshotCorrupt($"Compressed snapshot '{zstPath}' does not exist.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            long rawBytes = 0;
            long compressedBytes;
            string rawSha;
            string compressedSha;
            await using (var input = new FileStream(zstPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true))
            await using (var hashingCompressed = new HashingReadStream(input, long.MaxValue, leaveOpen: true))
            await using (var decompressor = CreateBoundedDecompressionStream(hashingCompressed, BufferBytes, leaveOpen: true))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
            using (var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                int read;
                while ((read = await decompressor.ReadAsync(rented.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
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

            if (!string.IsNullOrEmpty(expectedRawSha256)
                && !string.Equals(rawSha, expectedRawSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new SnapshotCorrupt($"Decompressed snapshot SHA-256 {rawSha} does not match expected {expectedRawSha256}.");
            }

            File.Move(tempPath, destination, overwrite: true);
            return new DecompressedSnapshotInfo(destination, rawBytes, compressedBytes, rawSha, compressedSha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or InvalidDataException)
        {
            return new SnapshotCorrupt(ex.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
            StorageStreams.DeleteQuietly(tempPath);
        }
    }

    private static async Task<ProducerResult> ProduceCompressedAsync(
        string rawPath,
        BoundedPipe pipe,
        CancellationTokenSource linkedCts)
    {
        var token = linkedCts.Token;
        var rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            long rawBytes = 0;
            await using var input = new FileStream(rawPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
            await using var hashingOutput = new HashingWriteStream(pipe.Writer, leaveOpen: true);
            using var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var compressor = new CompressionStream(hashingOutput, Level, BufferBytes, leaveOpen: true))
            {
                int read;
                while ((read = await input.ReadAsync(rented.AsMemory(0, BufferBytes), token).ConfigureAwait(false)) > 0)
                {
                    if (rawBytes < MagicLength && !MagicPrefixMatches(rented.AsSpan(0, read), rawBytes))
                    {
                        var err = new SnapshotCodecError("Snapshot source is not a SQLite database.");
                        linkedCts.Cancel();
                        pipe.CompleteWriter();
                        return new ProducerResult(0, 0, string.Empty, string.Empty, err);
                    }

                    rawHash.AppendData(rented, 0, read);
                    await compressor.WriteAsync(rented.AsMemory(0, read), token).ConfigureAwait(false);
                    rawBytes += read;
                }
            }

            if (rawBytes < MagicLength)
            {
                var err = new SnapshotCodecError("Snapshot source is shorter than the SQLite header.");
                linkedCts.Cancel();
                pipe.CompleteWriter();
                return new ProducerResult(0, 0, string.Empty, string.Empty, err);
            }

            await hashingOutput.FlushAsync(token).ConfigureAwait(false);
            pipe.CompleteWriter();
            return new ProducerResult(
                rawBytes,
                hashingOutput.BytesWritten,
                Convert.ToHexStringLower(rawHash.GetCurrentHash()),
                hashingOutput.HashHex(),
                null);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            pipe.CompleteWriter();
            return new ProducerResult(0, 0, string.Empty, string.Empty, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException)
        {
            var err = new SnapshotCodecError(ex.Message);
            linkedCts.Cancel();
            pipe.CompleteWriter();
            return new ProducerResult(0, 0, string.Empty, string.Empty, err);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool MagicPrefixMatches(ReadOnlySpan<byte> chunk, long offset)
    {
        var start = (int)offset;
        var length = Math.Min(MagicLength - start, chunk.Length);
        return chunk[..length].SequenceEqual(SqliteMagic.Slice(start, length));
    }

    private readonly record struct ProducerResult(
        long RawBytes,
        long CompressedBytes,
        string RawSha256,
        string CompressedSha256,
        SnapshotCodecError? Error);

    private readonly record struct PipeChunk(byte[] Buffer, int Length);

    private sealed class BoundedPipe : IDisposable
    {
        private readonly Channel<PipeChunk> _channel = Channel.CreateBounded<PipeChunk>(new BoundedChannelOptions(PipeCapacity)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        public BoundedPipe(CancellationToken cancellationToken)
        {
            Writer = new PipeWriterStream(_channel.Writer, cancellationToken);
            Reader = new PipeReaderStream(_channel.Reader);
        }

        public Stream Writer { get; }

        public Stream Reader { get; }

        public void CompleteWriter() => _channel.Writer.TryComplete();

        public void Abort()
        {
            _channel.Writer.TryComplete();
            while (_channel.Reader.TryRead(out var leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }
        }

        public void Dispose()
        {
            Abort();
            Reader.Dispose();
            Writer.Dispose();
        }
    }

    private sealed class PipeWriterStream(ChannelWriter<PipeChunk> writer, CancellationToken defaultToken) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), defaultToken).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            buffer.Span.CopyTo(rented);
            var written = false;
            try
            {
                await writer.WriteAsync(new PipeChunk(rented, buffer.Length), cancellationToken).ConfigureAwait(false);
                written = true;
            }
            finally
            {
                if (!written)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class PipeReaderStream(ChannelReader<PipeChunk> reader) : Stream
    {
        private PipeChunk? _current;
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            while (_current is null)
            {
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return 0;
                }

                if (reader.TryRead(out var next))
                {
                    _current = next;
                    _offset = 0;
                }
            }

            var chunk = _current.Value;
            var available = chunk.Length - _offset;
            var toCopy = Math.Min(available, buffer.Length);
            chunk.Buffer.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            if (_offset >= chunk.Length)
            {
                ArrayPool<byte>.Shared.Return(chunk.Buffer);
                _current = null;
                _offset = 0;
            }

            return toCopy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && _current is { } active)
            {
                ArrayPool<byte>.Shared.Return(active.Buffer);
                _current = null;
            }

            base.Dispose(disposing);
        }
    }
}
