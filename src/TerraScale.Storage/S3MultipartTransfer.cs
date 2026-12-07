using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;

namespace TerraScale.Storage;

public sealed partial class S3MultipartTransfer
{
    public const int MaxMultipartParts = 10_000;

    private const int MaxControlBodyBytes = 1024 * 1024;

    private const string ChecksumAlgorithmHeader = "x-amz-checksum-algorithm";

    private const string ChecksumCrc32CHeader = "x-amz-checksum-crc32c";

    private readonly S3HttpTransport _transport;
    private readonly StorageConfig _config;

    public S3MultipartTransfer(S3HttpTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _config = transport.Config;
    }

    public async ValueTask<ObjectPutOutcome> PutMemoryAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (payload.Length > options.MaxBytes)
        {
            return StorageError.TooLarge(options.MaxBytes);
        }

        var sha256 = SigV4Signer.HexSha256(payload.Span);
        if (!string.IsNullOrEmpty(options.ExpectedSha256)
            && !string.Equals(sha256, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return StorageError.ChecksumMismatch(options.ExpectedSha256, sha256);
        }

        uint? crc32C = options.ComputeCrc32C ? Crc32C.Compute(payload.Span) : null;
        return await PutSingleBufferAsync(key, objectKey, payload, sha256, crc32C, options, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<MultipartStartOutcome> CreateMultipartUploadAsync(
        string key,
        string objectKey,
        string contentType,
        IReadOnlyDictionary<string, string>? metadata,
        bool useCrc32C,
        CancellationToken cancellationToken)
    {
        var mediaType = string.IsNullOrWhiteSpace(contentType) ? StorageStreams.DefaultContentType : contentType;
        using var exchange = await _transport.SendWithRetryAsync(
            () =>
            {
                var request = _transport.CreateRequest(HttpMethod.Post, objectKey, "uploads=");
                request.Content = new ByteArrayContent([]);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
                if (useCrc32C)
                {
                    request.Headers.TryAddWithoutValidation(ChecksumAlgorithmHeader, "CRC32C");
                }

                S3HttpTransport.ApplyMetadataHeaders(request, metadata);
                return request;
            },
            SigV4Signer.EmptyPayloadSha256,
            cancellationToken).ConfigureAwait(false);

        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var body = await StorageStreams.ReadBoundedAsync(stream, MaxControlBodyBytes, cancellationToken).ConfigureAwait(false);
        return body is not null && S3XmlCodec.ReadTopLevelValue(body, "UploadId") is { Length: > 0 } uploadId
            ? new MultipartStarted(key, uploadId)
            : StorageError.MalformedResponse((int)response.StatusCode, "CreateMultipartUpload returned no UploadId.");
    }

    public async ValueTask<MultipartPartOutcome> UploadPartAsync(
        string objectKey,
        string uploadId,
        int partNumber,
        ReadOnlyMemory<byte> payload,
        bool computeCrc32C,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(partNumber, MaxMultipartParts);
        var payloadSha256 = SigV4Signer.HexSha256(payload.Span);
        uint? crc32C = computeCrc32C ? Crc32C.Compute(payload.Span) : null;
        var crcBase64 = crc32C is { } crcValue ? Crc32C.ToBase64(crcValue) : null;
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"partNumber={partNumber}&uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}");

        using var exchange = await _transport.SendWithRetryAsync(
            () =>
            {
                var content = new ReadOnlyMemoryContent(payload);
                content.Headers.ContentLength = payload.Length;
                var request = _transport.CreateRequest(HttpMethod.Put, objectKey, query);
                request.Content = content;
                if (crcBase64 is not null)
                {
                    request.Headers.TryAddWithoutValidation(ChecksumCrc32CHeader, crcBase64);
                }

                return request;
            },
            payloadSha256,
            cancellationToken).ConfigureAwait(false);

        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return S3HttpTransport.ReadETag(response) is { Length: > 0 } etag
            ? new MultipartPartUploaded(partNumber, etag, payload.Length, crc32C)
            : StorageError.MalformedResponse(
                (int)response.StatusCode,
                $"UploadPart {partNumber.ToString(CultureInfo.InvariantCulture)} returned no ETag.");
    }

    public async ValueTask<MultipartCompleteOutcome> CompleteMultipartUploadAsync(
        string key,
        string objectKey,
        string uploadId,
        IReadOnlyList<MultipartPartUploaded> parts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var entries = new (int PartNumber, string ETag, string? Crc32CBase64)[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            entries[i] = (part.PartNumber, part.ETag, part.Crc32C is { } crc ? Crc32C.ToBase64(crc) : null);
        }

        var payload = Encoding.UTF8.GetBytes(S3XmlCodec.BuildCompleteMultipartUpload(entries));
        var payloadHash = SigV4Signer.HexSha256(payload);
        var query = $"uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}";

        using var exchange = await _transport.SendWithRetryAsync(
            () =>
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
                var request = _transport.CreateRequest(HttpMethod.Post, objectKey, query);
                request.Content = content;
                return request;
            },
            payloadHash,
            cancellationToken).ConfigureAwait(false);

        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            var error = await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (error.StatusCode == (int)HttpStatusCode.NotFound
                && string.Equals(error.Code, "NoSuchUpload", StringComparison.Ordinal))
            {
                var recoveredETag = await TryRecoverCompletedMultipartETagAsync(objectKey, parts.Count, cancellationToken)
                    .ConfigureAwait(false);
                if (recoveredETag is not null)
                {
                    return new MultipartCompleted(key, recoveredETag);
                }
            }

            return error;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var body = await StorageStreams.ReadBoundedAsync(stream, MaxControlBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null || body.Length == 0)
        {
            return new StorageError(
                (int)response.StatusCode,
                StorageError.MalformedResponseCode,
                "CompleteMultipartUpload returned an invalid response.");
        }

        var rootName = S3XmlCodec.ReadRootName(body);
        if (string.Equals(rootName, "Error", StringComparison.Ordinal))
        {
            var error = S3XmlCodec.ReadError(body);
            return new StorageError(
                (int)response.StatusCode,
                error?.Code ?? StorageError.MalformedResponseCode,
                error?.Message ?? "CompleteMultipartUpload failed.");
        }

        if (!string.Equals(rootName, "CompleteMultipartUploadResult", StringComparison.Ordinal))
        {
            return new StorageError(
                (int)response.StatusCode,
                StorageError.MalformedResponseCode,
                "CompleteMultipartUpload returned an invalid response.");
        }

        var etag = S3XmlCodec.ReadTopLevelValue(body, "ETag") is { Length: > 0 } bodyETag
            ? bodyETag
            : S3HttpTransport.ReadETag(response);
        return new MultipartCompleted(key, etag);
    }

    public async ValueTask<ObjectDeleteOutcome> AbortMultipartUploadAsync(
        string key,
        string objectKey,
        string uploadId,
        CancellationToken cancellationToken)
    {
        var query = $"uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}";
        using var exchange = await _transport.SendWithRetryAsync(
            () => _transport.CreateRequest(HttpMethod.Delete, objectKey, query),
            SigV4Signer.EmptyPayloadSha256,
            cancellationToken).ConfigureAwait(false);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            var error = await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (!S3HttpTransport.IsNotFound(error))
            {
                return error;
            }
        }

        return new ObjectDeleted(key);
    }

    public async ValueTask AbortMultipartQuietlyAsync(string objectKey, string uploadId)
    {
        using var timeout = new CancellationTokenSource(_config.RequestTimeout, _transport.TimeProvider);
        var query = $"uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}";
        try
        {
            using var exchange = await _transport.SendWithRetryAsync(
                () => _transport.CreateRequest(HttpMethod.Delete, objectKey, query),
                SigV4Signer.EmptyPayloadSha256,
                timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return;
        }
    }

    private async ValueTask<ObjectPutOutcome> PutSingleBufferAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        string sha256,
        uint? crc32C,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        var mediaType = string.IsNullOrWhiteSpace(options.ContentType) ? StorageStreams.DefaultContentType : options.ContentType;
        var crcBase64 = crc32C is { } crcValue ? Crc32C.ToBase64(crcValue) : null;
        using var exchange = await _transport.SendWithRetryAsync(
            () =>
            {
                var content = new ReadOnlyMemoryContent(payload);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
                content.Headers.ContentLength = payload.Length;
                var request = _transport.CreateRequest(HttpMethod.Put, objectKey);
                request.Content = content;
                if (crcBase64 is not null)
                {
                    request.Headers.TryAddWithoutValidation(ChecksumCrc32CHeader, crcBase64);
                }

                S3HttpTransport.ApplyMetadataHeaders(request, options.Metadata);
                return request;
            },
            sha256,
            cancellationToken).ConfigureAwait(false);

        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return new ObjectPutResult(key, payload.Length, S3HttpTransport.ReadETag(response), sha256, crc32C);
    }

    private Task[] StartWorkers(
        string objectKey,
        string uploadId,
        ChannelReader<PooledPart> reader,
        bool computeCrc32C,
        Lock stateLock,
        List<MultipartPartUploaded> uploadedParts,
        Action<StorageError> onError,
        Action<Exception> onException,
        CancellationToken cancellationToken)
    {
        var count = _config.MaxUploadConcurrency;
        var workers = new Task[count];
        for (var i = 0; i < count; i++)
        {
            workers[i] = Task.Run(
                async () =>
                {
                    try
                    {
                        await foreach (var part in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                        {
                            try
                            {
                                var uploaded = await UploadPartAsync(
                                    objectKey,
                                    uploadId,
                                    part.PartNumber,
                                    part.Buffer.AsMemory(0, part.Length),
                                    computeCrc32C,
                                    cancellationToken).ConfigureAwait(false);
                                var recorded = uploaded switch
                                {
                                    MultipartPartUploaded ok => RecordPart(stateLock, uploadedParts, ok),
                                    StorageError err => ReportPartError(onError, err),
                                };
                                if (!recorded)
                                {
                                    return;
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(part.Buffer);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        onException(ex);
                    }
                },
                CancellationToken.None);
        }

        return workers;
    }

    private async ValueTask<string?> TryRecoverCompletedMultipartETagAsync(
        string objectKey,
        int partCount,
        CancellationToken cancellationToken)
    {
        try
        {
            using var exchange = await _transport.SendWithRetryAsync(
                () => _transport.CreateRequest(HttpMethod.Head, objectKey),
                SigV4Signer.EmptyPayloadSha256,
                cancellationToken).ConfigureAwait(false);
            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var etag = S3HttpTransport.ReadETag(response);
            if (etag.Length == 0)
            {
                return null;
            }

            var suffix = string.Create(CultureInfo.InvariantCulture, $"-{partCount}");
            var quotedSuffix = string.Create(CultureInfo.InvariantCulture, $"-{partCount}\"");
            return etag.EndsWith(quotedSuffix, StringComparison.Ordinal) || etag.EndsWith(suffix, StringComparison.Ordinal)
                ? etag
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return null;
        }
    }

    private static bool HasCompletePartSequence(List<MultipartPartUploaded> uploadedParts, int expectedPartCount)
    {
        if (expectedPartCount <= 0 || uploadedParts.Count != expectedPartCount)
        {
            return false;
        }

        uploadedParts.Sort(static (left, right) => left.PartNumber.CompareTo(right.PartNumber));
        for (var i = 0; i < uploadedParts.Count; i++)
        {
            if (uploadedParts[i].PartNumber != i + 1)
            {
                return false;
            }
        }

        return true;
    }

    private static bool RecordPart(Lock stateLock, List<MultipartPartUploaded> parts, MultipartPartUploaded part)
    {
        lock (stateLock)
        {
            parts.Add(part);
        }

        return true;
    }

    private static bool ReportPartError(Action<StorageError> onError, StorageError error)
    {
        onError(error);
        return false;
    }

    private static void RecordWorkerError(
        Lock stateLock,
        ref StorageError? slot,
        StorageError error,
        CancellationTokenSource cts)
    {
        lock (stateLock)
        {
            slot ??= error;
        }

        cts.Cancel();
    }

    private static void RecordWorkerException(
        Lock stateLock,
        ref Exception? slot,
        Exception exception,
        CancellationTokenSource cts)
    {
        lock (stateLock)
        {
            slot ??= exception;
        }

        cts.Cancel();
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

    private static ObjectPutOutcome CompleteSuccess(
        ref bool completed,
        string key,
        long sizeBytes,
        string etag,
        string sha256,
        uint? crc32C)
    {
        completed = true;
        return new ObjectPutResult(key, sizeBytes, etag, sha256, crc32C);
    }

    private static async ValueTask<FillResult> FillBufferAsync(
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
            var read = await source.ReadAsync(buffer.AsMemory(offset, targetLength - offset), cancellationToken)
                .ConfigureAwait(false);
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

    private readonly record struct PooledPart(int PartNumber, byte[] Buffer, int Length);

    private readonly record struct FillResult(int BytesRead, bool ReachedEof, bool ExceededLimit);
}
