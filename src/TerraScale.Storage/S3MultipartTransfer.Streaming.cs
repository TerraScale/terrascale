using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Storage;

internal sealed partial class S3MultipartTransfer
{
    public async ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        string objectKey,
        Stream content,
        ObjectPutOptions options,
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);
        if (options.ContentLength is { } declared && declared > options.MaxBytes)
        {
            return StorageError.TooLarge(options.MaxBytes);
        }

        if (PartSizeFor(options.ContentLength) is not { } partSize)
        {
            return StorageError.TooLarge((long)StorageConfig.MaxMultipartPartBytes * MaxMultipartParts);
        }

        await using var source = new IdleTimeoutStream(content, _config.IdleReadTimeout, _transport.TimeProvider, leaveOpen: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var digest = new RunningDigest(sha, TracksCrc(options));
        var firstTarget = options.ContentLength is { } declaredLength && declaredLength >= 0 && declaredLength <= partSize
            ? Math.Min(partSize, Math.Max(1, (int)declaredLength + 1))
            : partSize;
        var first = ArrayPool<byte>.Shared.Rent(firstTarget);
        byte[]? second = null;
        try
        {
            var firstFill = await FillAsync(source, first, 0, firstTarget, options.MaxBytes, 0, cancellationToken).ConfigureAwait(false);
            if (firstFill.ExceededLimit)
            {
                return StorageError.TooLarge(options.MaxBytes);
            }

            var firstBytes = firstFill.BytesRead;
            var reachedEof = firstFill.ReachedEof;
            if (!reachedEof && firstBytes < partSize)
            {
                var expanded = ArrayPool<byte>.Shared.Rent(partSize);
                Buffer.BlockCopy(first, 0, expanded, 0, firstBytes);
                ArrayPool<byte>.Shared.Return(first);
                first = expanded;
                var rest = await FillAsync(source, first, firstBytes, partSize, options.MaxBytes, firstBytes, cancellationToken).ConfigureAwait(false);
                if (rest.ExceededLimit)
                {
                    return StorageError.TooLarge(options.MaxBytes);
                }

                firstBytes += rest.BytesRead;
                reachedEof = rest.ReachedEof;
            }

            digest.Append(first.AsSpan(0, firstBytes));
            var secondPeek = 0;
            if (!reachedEof)
            {
                second = ArrayPool<byte>.Shared.Rent(partSize);
                secondPeek = await source.ReadAsync(second.AsMemory(0, partSize), cancellationToken).ConfigureAwait(false);
            }

            if (secondPeek == 0)
            {
                if (firstBytes < options.ContentLength)
                {
                    return StorageError.Io("Source stream ended before its declared length.");
                }

                return await PutDigestedBufferAsync(key, objectKey, first.AsMemory(0, firstBytes), digest, options, lease, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (secondPeek > options.MaxBytes - firstBytes)
            {
                return StorageError.TooLarge(options.MaxBytes);
            }

            var producer = new StreamPartProducer(source, partSize, options.MaxBytes, digest, first, firstBytes, second!, secondPeek);
            first = null;
            second = null;
            return await UploadMultipartAsync(key, objectKey, options, lease, digest, producer.ProduceAsync, producer.Release, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (first is not null)
            {
                ArrayPool<byte>.Shared.Return(first);
            }

            if (second is not null)
            {
                ArrayPool<byte>.Shared.Return(second);
            }
        }
    }

    public async ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string objectKey,
        string filePath,
        ObjectPutOptions options,
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(options);
        SafeFileHandle handle;
        long fileLength;
        try
        {
            handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
            fileLength = RandomAccess.GetLength(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StorageError.Io(ex.Message);
        }

        using (handle)
        {
            if (fileLength > options.MaxBytes)
            {
                return StorageError.TooLarge(options.MaxBytes);
            }

            if (PartSizeFor(fileLength) is not { } partSize)
            {
                return StorageError.TooLarge((long)StorageConfig.MaxMultipartPartBytes * MaxMultipartParts);
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var digest = new RunningDigest(sha, TracksCrc(options));
            if (fileLength <= partSize)
            {
                var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, fileLength));
                try
                {
                    var read = await ReadFileRangeAsync(handle, buffer, 0, (int)fileLength, cancellationToken).ConfigureAwait(false);
                    if (read != fileLength)
                    {
                        return StorageError.Io("Source file ended before its original length.");
                    }

                    digest.Append(buffer.AsSpan(0, read));
                    return await PutDigestedBufferAsync(key, objectKey, buffer.AsMemory(0, read), digest, options, lease, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            var producer = new FilePartProducer(handle, fileLength, partSize, digest);
            return await UploadMultipartAsync(key, objectKey, options, lease, digest, producer.ProduceAsync, static () => { }, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private int? PartSizeFor(long? declaredLength)
    {
        var configured = _config.MultipartPartBytes;
        if (declaredLength is not { } length || length <= 0)
        {
            return configured;
        }

        var required = (length + MaxMultipartParts - 1) / MaxMultipartParts;
        return required > StorageConfig.MaxMultipartPartBytes ? null : (int)Math.Max(configured, required);
    }

    private async ValueTask<ObjectPutOutcome> PutDigestedBufferAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        RunningDigest digest,
        ObjectPutOptions options,
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        var shaHex = digest.ShaHex();
        if (ChecksumMismatch(options, shaHex) is { } mismatch)
        {
            return mismatch;
        }

        return await _transport.WithDeadlineAsync(
            _config.TransferTimeout,
            token => PutSingleBufferAsync(key, objectKey, payload, shaHex, digest.Crc, options, lease, token),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ObjectPutOutcome> UploadMultipartAsync(
        string key,
        string objectKey,
        ObjectPutOptions options,
        ObjectUploadLease lease,
        RunningDigest digest,
        Func<ChannelWriter<PooledPart>, CancellationToken, ValueTask<ProducedParts>> produce,
        Action releaseProducer,
        CancellationToken cancellationToken)
    {
        MultipartStartOutcome started;
        try
        {
            started = await _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                token => CreateMultipartUploadAsync(objectKey, options, lease, token),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            releaseProducer();
            throw;
        }

        var uploadId = started switch
        {
            MultipartStarted ok => ok.UploadId,
            StorageError => null,
        };
        if (uploadId is null)
        {
            releaseProducer();
            return started switch
            {
                MultipartStarted => StorageError.MalformedResponse(0, "Multipart upload did not start."),
                StorageError error => error,
            };
        }

        var completed = false;
        try
        {
            var channel = Channel.CreateBounded<PooledPart>(new BoundedChannelOptions(1)
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            using var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var state = new PartUploadState(uploadCts);
            var workers = StartWorkers(objectKey, uploadId, lease, channel.Reader, state, uploadCts.Token);
            ProducedParts produced;
            var stopWorkers = true;
            try
            {
                produced = await produce(channel.Writer, uploadCts.Token).ConfigureAwait(false);
                stopWorkers = produced.Error is not null;
            }
            catch (OperationCanceledException) when (uploadCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                produced = default;
            }
            finally
            {
                if (stopWorkers)
                {
                    await uploadCts.CancelAsync().ConfigureAwait(false);
                }

                releaseProducer();
                channel.Writer.TryComplete();
                await AwaitWorkersAndDrainAsync(workers, channel.Reader).ConfigureAwait(false);
            }

            if (produced.Error is { } producerError)
            {
                return producerError;
            }

            if (state.Failure is { } partError)
            {
                return partError;
            }

            if (state.Exception is { } partException)
            {
                ExceptionDispatchInfo.Throw(partException);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (produced.TotalBytes < options.ContentLength)
            {
                return StorageError.Io("Source stream ended before its declared length.");
            }

            var shaHex = digest.ShaHex();
            if (ChecksumMismatch(options, shaHex) is { } mismatch)
            {
                return mismatch;
            }

            if (state.OrderedParts(produced.PartCount) is not { } parts)
            {
                return StorageError.Transport("Multipart upload is missing one or more parts.");
            }

            var finished = await _transport.WithDeadlineAsync(
                _config.TransferTimeout,
                token => CompleteMultipartUploadAsync(objectKey, uploadId, parts, produced.TotalBytes, shaHex, options, lease, token),
                cancellationToken).ConfigureAwait(false);
            completed = finished switch
            {
                MultipartCompleted => true,
                StorageError => false,
            };
            return finished switch
            {
                MultipartCompleted done => new ObjectPutResult(key, produced.TotalBytes, done.ETag, shaHex, options.ComputeCrc32C ? digest.Crc : null),
                StorageError error => error,
            };
        }
        finally
        {
            if (!completed)
            {
                await AbortQuietlyAsync(objectKey, uploadId).ConfigureAwait(false);
            }
        }
    }

    private Task[] StartWorkers(
        string objectKey,
        string uploadId,
        ObjectUploadLease lease,
        ChannelReader<PooledPart> reader,
        PartUploadState state,
        CancellationToken cancellationToken)
    {
        var workers = new Task[_config.MaxUploadConcurrency];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(
                async () =>
                {
                    try
                    {
                        await foreach (var part in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                        {
                            MultipartPartOutcome uploaded;
                            try
                            {
                                uploaded = await _transport.WithDeadlineAsync(
                                    _config.TransferTimeout,
                                    token => UploadPartAsync(objectKey, uploadId, part.PartNumber, part.Buffer.AsMemory(0, part.Length), lease, token),
                                    cancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(part.Buffer);
                            }

                            if (!state.Record(uploaded))
                            {
                                return;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        state.Fail(ex);
                    }
                },
                CancellationToken.None);
        }

        return workers;
    }

    private static async ValueTask AwaitWorkersAndDrainAsync(Task[] workers, ChannelReader<PooledPart> reader)
    {
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            while (reader.TryRead(out var remaining))
            {
                ArrayPool<byte>.Shared.Return(remaining.Buffer);
            }
        }
    }

    private static async ValueTask<FillResult> FillAsync(
        Stream source,
        byte[] buffer,
        int startOffset,
        int targetLength,
        long maxBytes,
        long alreadyRead,
        CancellationToken cancellationToken)
    {
        var offset = startOffset;
        while (offset < targetLength)
        {
            var read = await source.ReadAsync(buffer.AsMemory(offset, targetLength - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return new FillResult(offset - startOffset, ReachedEof: true, ExceededLimit: false);
            }

            if (read > maxBytes - (alreadyRead + (offset - startOffset)))
            {
                return new FillResult(offset - startOffset, ReachedEof: false, ExceededLimit: true);
            }

            offset += read;
        }

        return new FillResult(offset - startOffset, ReachedEof: false, ExceededLimit: false);
    }

    private static async ValueTask<int> ReadFileRangeAsync(
        SafeFileHandle handle,
        byte[] buffer,
        long fileOffset,
        int length,
        CancellationToken cancellationToken)
    {
        var filled = 0;
        while (filled < length)
        {
            var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(filled, length - filled), fileOffset + filled, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        return filled;
    }

    private readonly record struct PooledPart(int PartNumber, byte[] Buffer, int Length);

    private readonly record struct FillResult(int BytesRead, bool ReachedEof, bool ExceededLimit);

    private readonly record struct ProducedParts(int PartCount, long TotalBytes, StorageError? Error);
}
