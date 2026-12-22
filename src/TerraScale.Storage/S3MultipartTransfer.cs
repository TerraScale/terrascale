using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace TerraScale.Storage;

internal sealed partial class S3MultipartTransfer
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
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (payload.Length > options.MaxBytes)
        {
            return StorageError.TooLarge(options.MaxBytes);
        }

        var sha256 = SigV4Signer.HexSha256(payload.Span);
        if (ChecksumMismatch(options, sha256) is { } mismatch)
        {
            return mismatch;
        }

        uint? crc32C = TracksCrc(options) ? Crc32C.Compute(payload.Span) : null;
        return await _transport.WithDeadlineAsync(
            _config.RequestTimeout,
            token => PutSingleBufferAsync(key, objectKey, payload, sha256, crc32C, options, lease, token),
            cancellationToken).ConfigureAwait(false);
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
            if (!S3HttpTransport.IsNotFound(error) && !IsNoSuchUpload(error))
            {
                return error;
            }
        }

        return new ObjectDeleted(key);
    }

    private bool TracksCrc(ObjectPutOptions options) => options.ComputeCrc32C || _config.SendChecksumHeaders;

    private static StorageError? ChecksumMismatch(ObjectPutOptions options, string actualSha256) =>
        !string.IsNullOrEmpty(options.ExpectedSha256)
        && !string.Equals(actualSha256, options.ExpectedSha256, StringComparison.OrdinalIgnoreCase)
            ? StorageError.ChecksumMismatch(options.ExpectedSha256, actualSha256)
            : null;

    private static bool IsNoSuchUpload(StorageError error) =>
        error.StatusCode == (int)HttpStatusCode.NotFound && string.Equals(error.Code, "NoSuchUpload", StringComparison.Ordinal);

    private async ValueTask<MultipartStartOutcome> CreateMultipartUploadAsync(
        string objectKey,
        ObjectPutOptions options,
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        var sent = await _transport.UploadWithRetryAsync(
            () =>
            {
                var request = _transport.CreateRequest(HttpMethod.Post, objectKey, "uploads=");
                request.Content = new ByteArrayContent([]);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(options.ContentType);
                if (_config.SendChecksumHeaders)
                {
                    request.Headers.TryAddWithoutValidation(ChecksumAlgorithmHeader, "CRC32C");
                }

                S3HttpTransport.ApplyMetadataHeaders(request, options.Metadata);
                return request;
            },
            SigV4Signer.EmptyPayloadSha256,
            new S3HttpTransport.UploadCharge(lease, 0),
            cancellationToken,
            retryAfterSend: false).ConfigureAwait(false);
        if (sent is StorageError refused)
        {
            return refused;
        }

        using var exchange = Exchange(sent);

        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var body = await StorageStreams.ReadBoundedAsync(stream, MaxControlBodyBytes, cancellationToken).ConfigureAwait(false);
        return body is not null && S3XmlCodec.ReadTopLevelValue(body, "UploadId") is { Length: > 0 } uploadId
            ? new MultipartStarted(uploadId)
            : StorageError.MalformedResponse((int)response.StatusCode, "CreateMultipartUpload returned no UploadId.");
    }

    private async ValueTask<MultipartPartOutcome> UploadPartAsync(
        string objectKey,
        string uploadId,
        int partNumber,
        ReadOnlyMemory<byte> payload,
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        var payloadSha256 = SigV4Signer.HexSha256(payload.Span);
        uint? crc32C = _config.SendChecksumHeaders ? Crc32C.Compute(payload.Span) : null;
        var crcBase64 = crc32C is { } crcValue ? Crc32C.ToBase64(crcValue) : null;
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"partNumber={partNumber}&uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}");

        var sent = await _transport.UploadWithRetryAsync(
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
            new S3HttpTransport.UploadCharge(lease, payload.Length),
            cancellationToken).ConfigureAwait(false);
        if (sent is StorageError refused)
        {
            return refused;
        }

        using var exchange = Exchange(sent);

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

    private async ValueTask<MultipartCompleteOutcome> CompleteMultipartUploadAsync(
        string objectKey,
        string uploadId,
        List<MultipartPartUploaded> parts,
        long expectedSizeBytes,
        string expectedSha256,
        ObjectPutOptions options,
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        var entries = new (int PartNumber, string ETag, string? Crc32CBase64)[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            entries[i] = (part.PartNumber, part.ETag, part.Crc32C is { } crc ? Crc32C.ToBase64(crc) : null);
        }

        var payload = Encoding.UTF8.GetBytes(S3XmlCodec.BuildCompleteMultipartUpload(entries));
        var payloadHash = SigV4Signer.HexSha256(payload);
        var query = $"uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}";

        var sent = await _transport.UploadWithRetryAsync(
            () =>
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
                var request = _transport.CreateRequest(HttpMethod.Post, objectKey, query);
                request.Content = content;
                return request;
            },
            payloadHash,
            new S3HttpTransport.UploadCharge(lease, payload.Length, Finalizing: true),
            cancellationToken).ConfigureAwait(false);
        if (sent is StorageError refused)
        {
            return refused;
        }

        using var exchange = Exchange(sent);

        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            var error = await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (IsNoSuchUpload(error)
                && await TryRecoverCompletedETagAsync(objectKey, expectedSizeBytes, expectedSha256, options, cancellationToken)
                    .ConfigureAwait(false) is { } recoveredETag)
            {
                return new MultipartCompleted(recoveredETag);
            }

            return error;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var body = await StorageStreams.ReadBoundedAsync(stream, MaxControlBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null || body.Length == 0)
        {
            return StorageError.MalformedResponse((int)response.StatusCode, "CompleteMultipartUpload returned an invalid response.");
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
            return StorageError.MalformedResponse((int)response.StatusCode, "CompleteMultipartUpload returned an invalid response.");
        }

        var etag = S3XmlCodec.ReadTopLevelValue(body, "ETag") is { Length: > 0 } bodyETag
            ? bodyETag
            : S3HttpTransport.ReadETag(response);
        return string.IsNullOrWhiteSpace(etag)
            ? StorageError.MalformedResponse((int)response.StatusCode, "CompleteMultipartUpload returned no ETag.")
            : new MultipartCompleted(etag);
    }

    private async ValueTask<string?> TryRecoverCompletedETagAsync(
        string objectKey,
        long expectedSizeBytes,
        string expectedSha256,
        ObjectPutOptions options,
        CancellationToken cancellationToken)
    {
        using var exchange = await _transport.SendWithRetryAsync(
            () => _transport.CreateRequest(HttpMethod.Get, objectKey),
            SigV4Signer.EmptyPayloadSha256,
            cancellationToken).ConfigureAwait(false);
        var response = exchange.Response;
        var etag = S3HttpTransport.ReadETag(response);
        if (response.StatusCode != HttpStatusCode.OK
            || string.IsNullOrWhiteSpace(etag)
            || response.Content.Headers.Contains("Content-Range")
            || response.Content.Headers.ContentLength != expectedSizeBytes
            || !MediaTypeHeaderValue.Parse(options.ContentType).Equals(response.Content.Headers.ContentType))
        {
            return null;
        }

        var metadata = S3HttpTransport.ExtractMetadata(response);
        if (metadata.Count != (options.Metadata?.Count ?? 0))
        {
            return null;
        }

        if (options.Metadata is { } expected)
        {
            foreach (var (name, value) in expected)
            {
                if (!metadata.TryGetValue(name, out var actual) || !string.Equals(value, actual, StringComparison.Ordinal))
                {
                    return null;
                }
            }
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var hashed = new HashingReadStream(stream, expectedSizeBytes, leaveOpen: true);
        await hashed.CopyToAsync(Stream.Null, StorageStreams.BufferBytes, cancellationToken).ConfigureAwait(false);
        return hashed.BytesRead == expectedSizeBytes && string.Equals(hashed.HashHex(), expectedSha256, StringComparison.Ordinal)
            ? etag
            : null;
    }

    private static S3HttpTransport.S3Exchange Exchange(S3HttpTransport.S3SendOutcome sent) => sent switch
    {
        S3HttpTransport.S3Exchange exchange => exchange,
        StorageError refused => throw new UnreachableException(refused.Detail),
    };

    private async ValueTask AbortQuietlyAsync(string objectKey, string uploadId)
    {
        try
        {
            await _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                token => AbortMultipartUploadAsync(objectKey, objectKey, uploadId, token),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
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
        ObjectUploadLease lease,
        CancellationToken cancellationToken)
    {
        var crcBase64 = _config.SendChecksumHeaders && crc32C is { } crcValue ? Crc32C.ToBase64(crcValue) : null;
        var sent = await _transport.UploadWithRetryAsync(
            () =>
            {
                var content = new ReadOnlyMemoryContent(payload);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(options.ContentType);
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
            new S3HttpTransport.UploadCharge(lease, payload.Length),
            cancellationToken).ConfigureAwait(false);
        if (sent is StorageError refused)
        {
            return refused;
        }

        using var exchange = Exchange(sent);

        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return new ObjectPutResult(key, payload.Length, S3HttpTransport.ReadETag(response), sha256, options.ComputeCrc32C ? crc32C : null);
    }
}
