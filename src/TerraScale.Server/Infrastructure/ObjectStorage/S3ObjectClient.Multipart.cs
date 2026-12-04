using System.Globalization;
using System.Net.Http.Headers;
using System.Text;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public sealed partial class S3ObjectClient
{
    public const long MultipartThresholdBytes = 64L * 1024 * 1024;

    public const long MultipartPartBytes = 64L * 1024 * 1024;

    public const int MaxMultipartParts = 10_000;

    private const int MaxControlBodyBytes = 1024 * 1024;

    private readonly union MultipartStartOutcome(string, S3Error);

    private readonly union MultipartPartOutcome(string, S3Error);

    private async ValueTask<S3PutOutcome> PutMultipartAsync(
        string key,
        string objectKey,
        string filePath,
        long length,
        string mediaType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        var partSize = Math.Max(MultipartPartBytes, (length + MaxMultipartParts - 1) / MaxMultipartParts);
        var started = await StartMultipartAsync(objectKey, mediaType, metadata, cancellationToken);
        var uploadId = started switch
        {
            string id => id,
            S3Error => null,
        };
        if (uploadId is null)
        {
            return started switch
            {
                string => new S3Error(0, S3Error.MalformedResponseCode, "Multipart upload did not start."),
                S3Error error => error,
            };
        }

        var completed = false;
        try
        {
            var parts = new List<(int PartNumber, string ETag)>();
            var partNumber = 1;
            for (long offset = 0; offset < length; offset += partSize, partNumber++)
            {
                var size = Math.Min(partSize, length - offset);
                var uploaded = await UploadPartAsync(objectKey, uploadId, partNumber, filePath, offset, size, cancellationToken);
                var failure = uploaded switch
                {
                    string => (S3Error?)null,
                    S3Error error => error,
                };
                if (failure is { } failedPart)
                {
                    return failedPart;
                }

                parts.Add((partNumber, uploaded switch
                {
                    string etag => etag,
                    S3Error => string.Empty,
                }));
            }

            var finished = await CompleteMultipartAsync(objectKey, uploadId, parts, cancellationToken);
            completed = finished switch
            {
                string => true,
                S3Error => false,
            };
            return finished switch
            {
                string etag => new S3ObjectPut(key, length, etag, string.Empty),
                S3Error error => error,
            };
        }
        finally
        {
            if (!completed)
            {
                await AbortMultipartQuietlyAsync(objectKey, uploadId);
            }
        }
    }

    private async ValueTask<MultipartStartOutcome> StartMultipartAsync(
        string objectKey,
        string mediaType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        using var exchange = await SendWithRetryAsync(
            () =>
            {
                var request = CreateRequest(HttpMethod.Post, objectKey, "uploads=");
                request.Content = new ByteArrayContent([]);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
                AddMetadata(request, metadata);
                return request;
            },
            SigV4Signer.EmptyPayloadSha256,
            cancellationToken);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await ReadErrorAsync(response, cancellationToken);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var body = await S3Streams.ReadBoundedAsync(stream, MaxControlBodyBytes, cancellationToken);
        return body is not null && S3Xml.ReadTopLevelValue(body, "UploadId") is { Length: > 0 } uploadId
            ? uploadId
            : new S3Error((int)response.StatusCode, S3Error.MalformedResponseCode, "CreateMultipartUpload returned no UploadId.");
    }

    private async ValueTask<MultipartPartOutcome> UploadPartAsync(
        string objectKey,
        string uploadId,
        int partNumber,
        string filePath,
        long offset,
        long size,
        CancellationToken cancellationToken)
    {
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"partNumber={partNumber}&uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}");
        using var exchange = await SendWithRetryAsync(
            () =>
            {
                var source = OpenRead(filePath);
                source.Seek(offset, SeekOrigin.Begin);
                var content = new StreamContent(new FileSegmentStream(source, size), S3Streams.BufferBytes);
                content.Headers.ContentLength = size;
                var request = CreateRequest(HttpMethod.Put, objectKey, query);
                request.Content = content;
                return request;
            },
            SigV4Signer.UnsignedPayload,
            cancellationToken);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await ReadErrorAsync(response, cancellationToken);
        }

        return ReadETag(response) is { Length: > 0 } etag
            ? etag
            : new S3Error((int)response.StatusCode, S3Error.MalformedResponseCode, $"UploadPart {partNumber} returned no ETag.");
    }

    private async ValueTask<MultipartPartOutcome> CompleteMultipartAsync(
        string objectKey,
        string uploadId,
        IReadOnlyList<(int PartNumber, string ETag)> parts,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(S3Xml.BuildCompleteMultipartUpload(parts));
        var payloadHash = SigV4Signer.HexSha256(payload);
        var query = $"uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}";
        using var exchange = await SendWithRetryAsync(
            () =>
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
                var request = CreateRequest(HttpMethod.Post, objectKey, query);
                request.Content = content;
                return request;
            },
            payloadHash,
            cancellationToken);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await ReadErrorAsync(response, cancellationToken);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var body = await S3Streams.ReadBoundedAsync(stream, MaxControlBodyBytes, cancellationToken) ?? [];
        if (string.Equals(S3Xml.ReadRootName(body), "Error", StringComparison.Ordinal))
        {
            var error = S3Xml.ReadError(body);
            return new S3Error(
                (int)response.StatusCode,
                error?.Code ?? S3Error.MalformedResponseCode,
                error?.Message ?? "CompleteMultipartUpload failed.");
        }

        return S3Xml.ReadTopLevelValue(body, "ETag") is { Length: > 0 } etag ? etag : ReadETag(response);
    }

    private async ValueTask AbortMultipartQuietlyAsync(string objectKey, string uploadId)
    {
        using var timeout = new CancellationTokenSource(_config.RequestTimeout, _timeProvider);
        var query = $"uploadId={SigV4Signer.UriEncode(uploadId, keepSlash: false)}";
        try
        {
            using var exchange = await SendWithRetryAsync(
                () => CreateRequest(HttpMethod.Delete, objectKey, query),
                SigV4Signer.EmptyPayloadSha256,
                timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return;
        }
    }

    private sealed class FileSegmentStream(Stream inner, long segmentLength) : Stream
    {
        private readonly long _length = segmentLength;
        private long _remaining = segmentLength;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _length - _remaining;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
