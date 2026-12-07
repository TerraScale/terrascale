using System.Buffers;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Storage;

public sealed partial class S3MultipartTransfer
{
    public async ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        string objectKey,
        Stream content,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);
        if (options.ContentLength is { } declared && declared > options.MaxBytes)
        {
            return StorageError.TooLarge(options.MaxBytes);
        }

        using var deadline = _transport.CreateDeadline(_config.TransferTimeout, cancellationToken);
        var token = deadline.Token;
        var partSize = _config.MultipartPartBytes;
        var firstBuffer = ArrayPool<byte>.Shared.Rent(partSize);
        var firstReturned = false;
        byte[]? secondBuffer = null;
        var secondReturned = true;
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            uint wholeCrc = 0;
            long totalRead = 0;

            var firstFill = await FillBufferAsync(content, firstBuffer, 0, partSize, options.MaxBytes, totalRead, token)
                .ConfigureAwait(false);
            if (firstFill.ExceededLimit)
            {
                return StorageError.TooLarge(options.MaxBytes);
            }

            totalRead += firstFill.BytesRead;
            sha.AppendData(firstBuffer, 0, firstFill.BytesRead);
            if (options.ComputeCrc32C && firstFill.BytesRead > 0)
            {
                wholeCrc = Crc32C.Append(wholeCrc, firstBuffer.AsSpan(0, firstFill.BytesRead));
            }

            if (firstFill.ReachedEof || firstFill.BytesRead < partSize)
            {
                var shaHex = Convert.ToHexStringLower(sha.GetCurrentHash());
                if (!string.IsNullOrEmpty(options.ExpectedSha256)
                    && !string.Equals(shaHex, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return StorageError.ChecksumMismatch(options.ExpectedSha256, shaHex);
                }

                uint? singleCrc = options.ComputeCrc32C ? wholeCrc : null;
                return await PutSingleBufferAsync(
                    key,
                    objectKey,
                    firstBuffer.AsMemory(0, firstFill.BytesRead),
                    shaHex,
                    singleCrc,
                    options,
                    token).ConfigureAwait(false);
            }

            secondBuffer = ArrayPool<byte>.Shared.Rent(partSize);
            secondReturned = false;
            var secondPeek = await content.ReadAsync(secondBuffer.AsMemory(0, partSize), token).ConfigureAwait(false);
            if (secondPeek == 0)
            {
                ArrayPool<byte>.Shared.Return(secondBuffer);
                secondReturned = true;
                var shaHex = Convert.ToHexStringLower(sha.GetCurrentHash());
                if (!string.IsNullOrEmpty(options.ExpectedSha256)
                    && !string.Equals(shaHex, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return StorageError.ChecksumMismatch(options.ExpectedSha256, shaHex);
                }

                uint? singleCrc = options.ComputeCrc32C ? wholeCrc : null;
                return await PutSingleBufferAsync(
                    key,
                    objectKey,
                    firstBuffer.AsMemory(0, firstFill.BytesRead),
                    shaHex,
                    singleCrc,
                    options,
                    token).ConfigureAwait(false);
            }

            if (secondPeek > options.MaxBytes - totalRead)
            {
                return StorageError.TooLarge(options.MaxBytes);
            }

            var started = await CreateMultipartUploadAsync(
                key,
                objectKey,
                options.ContentType,
                options.Metadata,
                options.ComputeCrc32C,
                token).ConfigureAwait(false);
            var uploadId = started switch
            {
                MultipartStarted s => s.UploadId,
                StorageError => null,
            };
            if (uploadId is null)
            {
                return started switch
                {
                    MultipartStarted => StorageError.MalformedResponse(0, "Multipart upload did not start."),
                    StorageError error => error,
                };
            }

            var firstPart = new PooledPart(1, firstBuffer, firstFill.BytesRead);
            firstReturned = true;
            var secondInitial = secondBuffer;
            secondReturned = true;
            return await UploadStreamMultipartAsync(
                key,
                objectKey,
                uploadId,
                content,
                firstPart,
                secondInitial,
                secondPeek,
                partSize,
                totalRead,
                sha,
                wholeCrc,
                options,
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
        finally
        {
            if (!firstReturned)
            {
                ArrayPool<byte>.Shared.Return(firstBuffer);
            }

            if (!secondReturned && secondBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(secondBuffer);
            }
        }
    }

    public async ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string objectKey,
        string filePath,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(options);
        using var deadline = _transport.CreateDeadline(_config.TransferTimeout, cancellationToken);
        var token = deadline.Token;
        SafeFileHandle? handle = null;
        long fileLength;
        try
        {
            handle = File.OpenHandle(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
            fileLength = RandomAccess.GetLength(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            handle?.Dispose();
            return StorageError.Io(ex.Message);
        }
        catch
        {
            handle?.Dispose();
            throw;
        }

        using (handle)
        {
            if (fileLength > options.MaxBytes)
            {
                return StorageError.TooLarge(options.MaxBytes);
            }

            var requiredPartSize = fileLength > 0
                ? (fileLength + MaxMultipartParts - 1) / MaxMultipartParts
                : _config.MultipartPartBytes;
            if (requiredPartSize > StorageConfig.MaxMultipartPartBytes)
            {
                return StorageError.TooLarge((long)StorageConfig.MaxMultipartPartBytes * MaxMultipartParts);
            }

            var partSize = (int)Math.Max(_config.MultipartPartBytes, requiredPartSize);
            if (fileLength <= partSize)
            {
                return await PutSmallFileAsync(key, objectKey, handle, (int)fileLength, options, deadline, token)
                    .ConfigureAwait(false);
            }

            return await PutLargeFileAsync(key, objectKey, handle, fileLength, partSize, options, deadline, token)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask<ObjectPutOutcome> UploadStreamMultipartAsync(
        string key,
        string objectKey,
        string uploadId,
        Stream content,
        PooledPart firstPart,
        byte[] secondInitialBuffer,
        int secondInitialLength,
        int partSize,
        long initialTotalRead,
        IncrementalHash sha,
        uint initialCrc,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        var completed = false;
        try
        {
            var channel = Channel.CreateBounded<PooledPart>(new BoundedChannelOptions(_config.MaxUploadConcurrency)
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

            using var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stateLock = new Lock();
            var uploadedParts = new List<MultipartPartUploaded>();
            StorageError? workerFailure = null;
            Exception? workerException = null;

            var workers = StartWorkers(
                objectKey,
                uploadId,
                channel.Reader,
                options.ComputeCrc32C,
                stateLock,
                uploadedParts,
                error => RecordWorkerError(stateLock, ref workerFailure, error, uploadCts),
                ex => RecordWorkerException(stateLock, ref workerException, ex, uploadCts),
                uploadCts.Token);

            StorageError? producerError = null;
            var totalRead = initialTotalRead;
            var wholeCrc = initialCrc;
            var firstPartQueued = false;
            var expectedPartCount = 0;
            var producerFinished = false;
            byte[]? ownedBuffer = secondInitialBuffer;
            try
            {
                await channel.Writer.WriteAsync(firstPart, uploadCts.Token).ConfigureAwait(false);
                firstPartQueued = true;
                expectedPartCount = 1;

                var partNumber = 2;
                var currentOffset = secondInitialLength;

                while (ownedBuffer is not null)
                {
                    var fill = await FillBufferAsync(
                        content,
                        ownedBuffer,
                        currentOffset,
                        partSize,
                        options.MaxBytes,
                        totalRead + currentOffset,
                        uploadCts.Token).ConfigureAwait(false);
                    if (fill.ExceededLimit)
                    {
                        producerError = StorageError.TooLarge(options.MaxBytes);
                        uploadCts.Cancel();
                        break;
                    }

                    var partLength = currentOffset + fill.BytesRead;
                    totalRead += partLength;
                    sha.AppendData(ownedBuffer, 0, partLength);
                    if (options.ComputeCrc32C && partLength > 0)
                    {
                        wholeCrc = Crc32C.Append(wholeCrc, ownedBuffer.AsSpan(0, partLength));
                    }

                    if (partNumber > MaxMultipartParts)
                    {
                        producerError = StorageError.TooLarge((long)partSize * MaxMultipartParts);
                        uploadCts.Cancel();
                        break;
                    }

                    await channel.Writer.WriteAsync(new PooledPart(partNumber, ownedBuffer, partLength), uploadCts.Token)
                        .ConfigureAwait(false);
                    ownedBuffer = null;
                    expectedPartCount++;

                    if (fill.ReachedEof)
                    {
                        break;
                    }

                    partNumber++;
                    ownedBuffer = ArrayPool<byte>.Shared.Rent(partSize);
                    var peek = await content.ReadAsync(ownedBuffer.AsMemory(0, partSize), uploadCts.Token)
                        .ConfigureAwait(false);
                    if (peek == 0)
                    {
                        break;
                    }

                    if (peek > options.MaxBytes - totalRead)
                    {
                        producerError = StorageError.TooLarge(options.MaxBytes);
                        uploadCts.Cancel();
                        break;
                    }

                    currentOffset = peek;
                }

                producerFinished = true;
            }
            catch (OperationCanceledException) when (uploadCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                if (!producerFinished)
                {
                    uploadCts.Cancel();
                }

                if (!firstPartQueued)
                {
                    ArrayPool<byte>.Shared.Return(firstPart.Buffer);
                }

                if (ownedBuffer is not null)
                {
                    ArrayPool<byte>.Shared.Return(ownedBuffer);
                }

                channel.Writer.TryComplete();
                await AwaitWorkersAndDrainAsync(workers, channel.Reader).ConfigureAwait(false);
            }

            if (producerError is { } pErr)
            {
                return pErr;
            }

            if (workerFailure is { } wErr)
            {
                return wErr;
            }

            if (workerException is { } wEx)
            {
                return StorageError.Transport(wEx.Message);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var shaHex = Convert.ToHexStringLower(sha.GetCurrentHash());
            if (!string.IsNullOrEmpty(options.ExpectedSha256)
                && !string.Equals(shaHex, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return StorageError.ChecksumMismatch(options.ExpectedSha256, shaHex);
            }

            if (!HasCompletePartSequence(uploadedParts, expectedPartCount))
            {
                return new StorageError(0, StorageError.TransportCode, "Multipart upload is missing one or more parts.");
            }

            var finished = await CompleteMultipartUploadAsync(key, objectKey, uploadId, uploadedParts, cancellationToken)
                .ConfigureAwait(false);
            return finished switch
            {
                MultipartCompleted done => CompleteSuccess(ref completed, key, totalRead, done.ETag, shaHex, options.ComputeCrc32C ? wholeCrc : null),
                StorageError error => error,
            };
        }
        finally
        {
            if (!completed)
            {
                await AbortMultipartQuietlyAsync(objectKey, uploadId).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<ObjectPutOutcome> PutSmallFileAsync(
        string key,
        string objectKey,
        SafeFileHandle handle,
        int fileLength,
        ObjectPutOptions options,
        S3HttpTransport.RequestDeadline deadline,
        CancellationToken token)
    {
        var buffer = fileLength == 0 ? [] : ArrayPool<byte>.Shared.Rent(fileLength);
        try
        {
            var offset = 0;
            while (offset < fileLength)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(offset, fileLength - offset), offset, token)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            var slice = buffer.AsMemory(0, offset);
            var shaHex = SigV4Signer.HexSha256(slice.Span);
            if (!string.IsNullOrEmpty(options.ExpectedSha256)
                && !string.Equals(shaHex, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return StorageError.ChecksumMismatch(options.ExpectedSha256, shaHex);
            }

            uint? crc32C = options.ComputeCrc32C ? Crc32C.Compute(slice.Span) : null;
            return await PutSingleBufferAsync(key, objectKey, slice, shaHex, crc32C, options, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
        finally
        {
            if (fileLength > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private async ValueTask<ObjectPutOutcome> PutLargeFileAsync(
        string key,
        string objectKey,
        SafeFileHandle handle,
        long fileLength,
        int partSize,
        ObjectPutOptions options,
        S3HttpTransport.RequestDeadline deadline,
        CancellationToken token)
    {
        MultipartStartOutcome started;
        try
        {
            started = await CreateMultipartUploadAsync(
                key,
                objectKey,
                options.ContentType,
                options.Metadata,
                options.ComputeCrc32C,
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }

        var uploadId = started switch
        {
            MultipartStarted s => s.UploadId,
            StorageError => null,
        };
        if (uploadId is null)
        {
            return started switch
            {
                MultipartStarted => StorageError.MalformedResponse(0, "Multipart upload did not start."),
                StorageError error => error,
            };
        }

        var completed = false;
        try
        {
            var channel = Channel.CreateBounded<PooledPart>(new BoundedChannelOptions(_config.MaxUploadConcurrency)
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

            using var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stateLock = new Lock();
            var uploadedParts = new List<MultipartPartUploaded>();
            StorageError? workerFailure = null;
            Exception? workerException = null;

            var workers = StartWorkers(
                objectKey,
                uploadId,
                channel.Reader,
                options.ComputeCrc32C,
                stateLock,
                uploadedParts,
                error => RecordWorkerError(stateLock, ref workerFailure, error, uploadCts),
                ex => RecordWorkerException(stateLock, ref workerException, ex, uploadCts),
                uploadCts.Token);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            uint wholeCrc = 0;
            long totalRead = 0;
            var expectedPartCount = 0;
            var producerFinished = false;
            try
            {
                var partNumber = 1;
                long fileOffset = 0;
                while (fileOffset < fileLength)
                {
                    var targetLength = (int)Math.Min(partSize, fileLength - fileOffset);
                    var buffer = ArrayPool<byte>.Shared.Rent(targetLength);
                    var queued = false;
                    try
                    {
                        var filled = 0;
                        while (filled < targetLength)
                        {
                            var read = await RandomAccess.ReadAsync(
                                handle,
                                buffer.AsMemory(filled, targetLength - filled),
                                fileOffset + filled,
                                uploadCts.Token).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }

                            filled += read;
                        }

                        if (filled == 0)
                        {
                            break;
                        }

                        sha.AppendData(buffer, 0, filled);
                        if (options.ComputeCrc32C)
                        {
                            wholeCrc = Crc32C.Append(wholeCrc, buffer.AsSpan(0, filled));
                        }

                        totalRead += filled;
                        fileOffset += filled;
                        await channel.Writer.WriteAsync(new PooledPart(partNumber, buffer, filled), uploadCts.Token)
                            .ConfigureAwait(false);
                        queued = true;
                        expectedPartCount++;
                        partNumber++;
                    }
                    finally
                    {
                        if (!queued)
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }

                producerFinished = true;
            }
            catch (OperationCanceledException) when (uploadCts.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException) when (deadline.Expired)
            {
                return StorageError.Timeout(_config.TransferTimeout);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return StorageError.Io(ex.Message);
            }
            finally
            {
                if (!producerFinished)
                {
                    uploadCts.Cancel();
                }

                channel.Writer.TryComplete();
                await AwaitWorkersAndDrainAsync(workers, channel.Reader).ConfigureAwait(false);
            }

            if (workerFailure is { } wErr)
            {
                return wErr;
            }

            if (workerException is { } wEx)
            {
                return StorageError.Transport(wEx.Message);
            }

            if (deadline.Expired)
            {
                return StorageError.Timeout(_config.TransferTimeout);
            }

            token.ThrowIfCancellationRequested();

            var shaHex = Convert.ToHexStringLower(sha.GetCurrentHash());
            if (!string.IsNullOrEmpty(options.ExpectedSha256)
                && !string.Equals(shaHex, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return StorageError.ChecksumMismatch(options.ExpectedSha256, shaHex);
            }

            if (!HasCompletePartSequence(uploadedParts, expectedPartCount))
            {
                return new StorageError(0, StorageError.TransportCode, "Multipart upload is missing one or more parts.");
            }

            var finished = await CompleteMultipartUploadAsync(key, objectKey, uploadId, uploadedParts, token)
                .ConfigureAwait(false);
            return finished switch
            {
                MultipartCompleted done => CompleteSuccess(ref completed, key, totalRead, done.ETag, shaHex, options.ComputeCrc32C ? wholeCrc : null),
                StorageError error => error,
            };
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
        finally
        {
            if (!completed)
            {
                await AbortMultipartQuietlyAsync(objectKey, uploadId).ConfigureAwait(false);
            }
        }
    }
}
