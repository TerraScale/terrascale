using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace TerraScale.Storage;

public sealed class RemoteS3Backend : IDisposable
{
    public const int MaxBatchDeleteKeys = 1000;

    private const int MaxControlBodyBytes = 1024 * 1024;

    private readonly S3HttpTransport _transport;
    private readonly S3MultipartTransfer _multipart;
    private readonly StorageConfig _config;
    private readonly TimeProvider _timeProvider;

    public RemoteS3Backend(StorageConfig config, TimeProvider timeProvider, HttpClient? httpClient = null)
    {
        _transport = new S3HttpTransport(config, timeProvider, httpClient);
        _multipart = new S3MultipartTransfer(_transport);
        _config = config;
        _timeProvider = timeProvider;
    }

    public Uri BuildObjectUri(string? objectKey, string query = "") => _transport.BuildObjectUri(objectKey, query);

    public Uri PresignUrl(HttpMethod method, string objectKey, TimeSpan expiresIn) =>
        _transport.Signer.Presign(method, _transport.BuildObjectUri(objectKey), expiresIn);

    public ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        string objectKey,
        Stream content,
        ObjectPutOptions options,
        CancellationToken cancellationToken) =>
        _multipart.PutStreamAsync(key, objectKey, content, options, cancellationToken);

    public ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string objectKey,
        string filePath,
        ObjectPutOptions options,
        CancellationToken cancellationToken) =>
        _multipart.PutFileAsync(key, objectKey, filePath, options, cancellationToken);

    public ValueTask<ObjectPutOutcome> PutBytesAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions options,
        CancellationToken cancellationToken) =>
        _multipart.PutMemoryAsync(key, objectKey, payload, options, cancellationToken);

    public async ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        string objectKey,
        ObjectGetOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Range is { } range && !range.IsValid)
        {
            return StorageError.InvalidKey("Byte range is invalid.");
        }

        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        S3HttpTransport.S3Exchange? exchange = null;
        var transferred = false;
        try
        {
            exchange = await _transport.SendWithRetryAsync(
                () =>
                {
                    var request = _transport.CreateRequest(HttpMethod.Get, objectKey);
                    if (options.Range is { } requestedRange)
                    {
                        request.Headers.TryAddWithoutValidation("Range", requestedRange.ToHeaderValue());
                    }

                    if (!string.IsNullOrEmpty(options.IfMatch))
                    {
                        request.Headers.TryAddWithoutValidation("If-Match", options.IfMatch);
                    }

                    if (!string.IsNullOrEmpty(options.IfNoneMatch))
                    {
                        request.Headers.TryAddWithoutValidation("If-None-Match", options.IfNoneMatch);
                    }

                    return request;
                },
                SigV4Signer.EmptyPayloadSha256,
                deadline.Token).ConfigureAwait(false);

            var response = exchange.Response;
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return new ObjectNotModified(key, S3HttpTransport.ReadETag(response));
            }

            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                return new ObjectPreconditionFailed(key);
            }

            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                var total = ReadUnsatisfiableTotalLength(response);
                return new ObjectRangeNotSatisfiable(key, total);
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(key) : error;
            }

            var head = ExtractHead(key, response);
            if (options.Range is { } expectedRange
                && (response.StatusCode != HttpStatusCode.PartialContent
                    || head.ContentRange is not { } contentRange
                    || (expectedRange.Start >= 0 && contentRange.Start != expectedRange.Start)))
            {
                return new StorageError(
                    (int)response.StatusCode,
                    StorageError.MalformedResponseCode,
                    "Object storage did not honor the requested byte range.");
            }

            if (options.MaxBytes is { } maxBytes && head.SizeBytes > maxBytes)
            {
                return StorageError.TooLarge(maxBytes);
            }

            var rawStream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var idleTimeout = options.IdleTimeout ?? _config.IdleReadTimeout;
            Stream wrapped = new IdleTimeoutStream(rawStream, idleTimeout, _timeProvider, leaveOpen: false);
            if (options.MaxBytes is { } bound)
            {
                wrapped = new BoundedReadStream(wrapped, bound, leaveOpen: false);
            }

            var reader = new ObjectStreamReader(wrapped, head, exchange);
            transferred = true;
            return reader;
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
        finally
        {
            if (!transferred)
            {
                exchange?.Dispose();
            }
        }
    }

    public async ValueTask<ObjectFileOutcome> GetToFileAsync(
        string key,
        string objectKey,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var destination = Path.GetFullPath(destinationPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        using var deadline = _transport.CreateDeadline(_config.TransferTimeout, cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            using var exchange = await _transport.SendWithRetryAsync(
                () => _transport.CreateRequest(HttpMethod.Get, objectKey),
                SigV4Signer.EmptyPayloadSha256,
                deadline.Token).ConfigureAwait(false);
            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                var error = await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(key) : error;
            }

            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            {
                return StorageError.TooLarge(maxBytes);
            }

            await using var rawStream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using var timedStream = new IdleTimeoutStream(rawStream, _config.IdleReadTimeout, _timeProvider, leaveOpen: true);
            var copied = await StorageStreams.CopyBoundedAsync(timedStream, tempPath, maxBytes, deadline.Token)
                .ConfigureAwait(false);
            if (copied is not { } result)
            {
                return StorageError.TooLarge(maxBytes);
            }

            File.Move(tempPath, destination, overwrite: true);
            return new ObjectDownloaded(key, destination, result.SizeBytes, S3HttpTransport.ReadETag(response), result.Sha256);
        }
        catch (TimeoutException ex)
        {
            return new StorageError(0, StorageError.TimeoutCode, ex.Message);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            return StorageError.Transport(ex.Message);
        }
        finally
        {
            StorageStreams.DeleteQuietly(tempPath);
        }
    }

    public async ValueTask<ObjectBytesOutcome> GetBytesAsync(
        string key,
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        try
        {
            using var exchange = await _transport.SendWithRetryAsync(
                () => _transport.CreateRequest(HttpMethod.Get, objectKey),
                SigV4Signer.EmptyPayloadSha256,
                deadline.Token).ConfigureAwait(false);
            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                var error = await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(key) : error;
            }

            if (response.Content.Headers.ContentLength is { } declared && (declared > maxBytes || declared > Array.MaxLength))
            {
                return StorageError.TooLarge(maxBytes);
            }

            await using var rawStream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using var timedStream = new IdleTimeoutStream(rawStream, _config.IdleReadTimeout, _timeProvider, leaveOpen: true);
            var bytes = await StorageStreams.ReadBoundedAsync(timedStream, maxBytes, deadline.Token).ConfigureAwait(false);
            if (bytes is null)
            {
                return StorageError.TooLarge(maxBytes);
            }

            var contentType = response.Content.Headers.ContentType?.ToString() ?? StorageStreams.DefaultContentType;
            return new ObjectBytes(key, bytes, contentType, S3HttpTransport.ReadETag(response));
        }
        catch (TimeoutException ex)
        {
            return new StorageError(0, StorageError.TimeoutCode, ex.Message);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public async ValueTask<ObjectHeadOutcome> HeadAsync(
        string key,
        string objectKey,
        CancellationToken cancellationToken)
    {
        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        try
        {
            using var exchange = await _transport.SendWithRetryAsync(
                () => _transport.CreateRequest(HttpMethod.Head, objectKey),
                SigV4Signer.EmptyPayloadSha256,
                deadline.Token).ConfigureAwait(false);
            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                var error = await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(key) : error;
            }

            return ExtractHead(key, response);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public async ValueTask<ObjectDeleteOutcome> DeleteAsync(
        string key,
        string objectKey,
        CancellationToken cancellationToken)
    {
        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        try
        {
            using var exchange = await _transport.SendWithRetryAsync(
                () => _transport.CreateRequest(HttpMethod.Delete, objectKey),
                SigV4Signer.EmptyPayloadSha256,
                deadline.Token).ConfigureAwait(false);
            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                var error = await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                if (!S3HttpTransport.IsNotFound(error))
                {
                    return error;
                }
            }

            return new ObjectDeleted(key);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Required by S3 DeleteObjects Content-MD5 header.")]
    public async ValueTask<BatchDeleteOutcome> DeleteBatchAsync(
        IReadOnlyList<string> objectKeys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(objectKeys);
        if (objectKeys.Count == 0)
        {
            return new BatchDeleteResult(0, []);
        }

        var totalDeleted = 0;
        var allFailures = new List<BatchDeleteFailure>();
        for (var offset = 0; offset < objectKeys.Count; offset += MaxBatchDeleteKeys)
        {
            var count = Math.Min(MaxBatchDeleteKeys, objectKeys.Count - offset);
            var batch = new string[count];
            for (var i = 0; i < count; i++)
            {
                batch[i] = objectKeys[offset + i];
            }

            var payload = Encoding.UTF8.GetBytes(S3XmlCodec.BuildDeleteObjects(batch));
            var payloadSha256 = SigV4Signer.HexSha256(payload);
            var contentMd5 = MD5.HashData(payload);

            using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
            try
            {
                using var exchange = await _transport.SendWithRetryAsync(
                    () =>
                    {
                        var content = new ByteArrayContent(payload);
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
                        content.Headers.ContentMD5 = contentMd5;
                        var request = _transport.CreateRequest(HttpMethod.Post, objectKey: null, query: "delete=");
                        request.Content = content;
                        return request;
                    },
                    payloadSha256,
                    deadline.Token).ConfigureAwait(false);
                var response = exchange.Response;
                if (!response.IsSuccessStatusCode)
                {
                    return await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var parsed = await S3XmlCodec.ReadDeleteResultAsync(stream, deadline.Token).ConfigureAwait(false);
                foreach (var failure in parsed.Failures)
                {
                    allFailures.Add(new BatchDeleteFailure(_config.FromObjectKey(failure.Key), failure.Code, failure.Message));
                }

                totalDeleted += Math.Max(0, count - parsed.Failures.Count);
            }
            catch (XmlException ex)
            {
                return StorageError.MalformedResponse(200, ex.Message);
            }
            catch (OperationCanceledException) when (deadline.Expired)
            {
                return StorageError.Timeout(_config.RequestTimeout);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                return StorageError.Transport(ex.Message);
            }
        }

        return new BatchDeleteResult(totalDeleted, allFailures);
    }

    public async ValueTask<ObjectCopyOutcome> CopyAsync(
        string sourceKey,
        string sourceObjectKey,
        string destinationKey,
        string destinationObjectKey,
        IReadOnlyDictionary<string, string>? metadata,
        string? contentType,
        CancellationToken cancellationToken)
    {
        var copySource = $"/{SigV4Signer.UriEncode(_config.Bucket, keepSlash: false)}/{SigV4Signer.UriEncode(sourceObjectKey, keepSlash: true)}";
        var effectiveMetadata = metadata;
        var effectiveContentType = string.IsNullOrWhiteSpace(contentType) ? null : contentType;
        var replaceMetadata = effectiveMetadata is not null || effectiveContentType is not null;
        using var deadline = _transport.CreateDeadline(_config.TransferTimeout, cancellationToken);
        try
        {
            if (replaceMetadata && (effectiveMetadata is null || effectiveContentType is null))
            {
                using var headExchange = await _transport.SendWithRetryAsync(
                    () => _transport.CreateRequest(HttpMethod.Head, sourceObjectKey),
                    SigV4Signer.EmptyPayloadSha256,
                    deadline.Token).ConfigureAwait(false);
                var headResponse = headExchange.Response;
                if (!headResponse.IsSuccessStatusCode)
                {
                    var headError = await S3HttpTransport.ReadErrorAsync(headResponse, deadline.Token).ConfigureAwait(false);
                    return S3HttpTransport.IsNotFound(headError) ? new ObjectNotFound(sourceKey) : headError;
                }

                var sourceHead = ExtractHead(sourceKey, headResponse);
                effectiveMetadata ??= sourceHead.Metadata;
                effectiveContentType ??= sourceHead.ContentType;
            }

            using var exchange = await _transport.SendWithRetryAsync(
                () =>
                {
                    var request = _transport.CreateRequest(HttpMethod.Put, destinationObjectKey);
                    request.Headers.TryAddWithoutValidation("x-amz-copy-source", copySource);
                    if (replaceMetadata)
                    {
                        request.Headers.TryAddWithoutValidation("x-amz-metadata-directive", "REPLACE");
                        var content = new ByteArrayContent([]);
                        if (!string.IsNullOrWhiteSpace(effectiveContentType))
                        {
                            content.Headers.ContentType = MediaTypeHeaderValue.Parse(effectiveContentType);
                        }

                        request.Content = content;
                        S3HttpTransport.ApplyMetadataHeaders(request, effectiveMetadata);
                    }

                    return request;
                },
                SigV4Signer.EmptyPayloadSha256,
                deadline.Token).ConfigureAwait(false);

            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                var error = await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
                return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(sourceKey) : error;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var body = await StorageStreams.ReadBoundedAsync(stream, MaxControlBodyBytes, deadline.Token)
                .ConfigureAwait(false);
            if (body is null || body.Length == 0)
            {
                return new StorageError(
                    (int)response.StatusCode,
                    StorageError.MalformedResponseCode,
                    "CopyObject returned an invalid response.");
            }

            var rootName = S3XmlCodec.ReadRootName(body);
            if (string.Equals(rootName, "Error", StringComparison.Ordinal))
            {
                var err = S3XmlCodec.ReadError(body);
                return new StorageError(
                    (int)response.StatusCode,
                    err?.Code ?? StorageError.MalformedResponseCode,
                    err?.Message ?? "CopyObject failed.");
            }

            if (!string.Equals(rootName, "CopyObjectResult", StringComparison.Ordinal))
            {
                return new StorageError(
                    (int)response.StatusCode,
                    StorageError.MalformedResponseCode,
                    "CopyObject returned an invalid response.");
            }

            var etag = S3XmlCodec.ReadTopLevelValue(body, "ETag") is { Length: > 0 } bodyETag
                ? bodyETag
                : S3HttpTransport.ReadETag(response);
            return new ObjectCopied(destinationKey, etag);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public async ValueTask<ObjectListPageOutcome> ListPageAsync(
        ObjectListOptions options,
        string objectPrefix,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var maxKeys = Math.Clamp(options.MaxKeys, 1, 1000);
        var query = new StringBuilder(128);
        query.Append("list-type=2&max-keys=").Append(maxKeys.ToString(CultureInfo.InvariantCulture));
        if (objectPrefix.Length > 0)
        {
            query.Append("&prefix=").Append(SigV4Signer.UriEncode(objectPrefix, keepSlash: false));
        }

        if (!string.IsNullOrEmpty(options.Delimiter))
        {
            query.Append("&delimiter=").Append(SigV4Signer.UriEncode(options.Delimiter, keepSlash: false));
        }

        if (!string.IsNullOrEmpty(options.ContinuationToken))
        {
            query.Append("&continuation-token=").Append(SigV4Signer.UriEncode(options.ContinuationToken, keepSlash: false));
        }

        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        try
        {
            using var exchange = await _transport.SendWithRetryAsync(
                () => _transport.CreateRequest(HttpMethod.Get, objectKey: null, query: query.ToString()),
                SigV4Signer.EmptyPayloadSha256,
                deadline.Token).ConfigureAwait(false);
            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                return await S3HttpTransport.ReadErrorAsync(response, deadline.Token).ConfigureAwait(false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var rawPage = await S3XmlCodec.ReadListPageAsync(stream, deadline.Token).ConfigureAwait(false);
            var mappedObjects = new ObjectSummary[rawPage.Objects.Count];
            for (var i = 0; i < rawPage.Objects.Count; i++)
            {
                var item = rawPage.Objects[i];
                mappedObjects[i] = item with { Key = _config.FromObjectKey(item.Key) };
            }

            var mappedPrefixes = new string[rawPage.CommonPrefixes.Count];
            for (var i = 0; i < rawPage.CommonPrefixes.Count; i++)
            {
                mappedPrefixes[i] = _config.FromObjectKey(rawPage.CommonPrefixes[i]);
            }

            return new ObjectListPage(mappedObjects, mappedPrefixes, rawPage.IsTruncated, rawPage.NextContinuationToken);
        }
        catch (XmlException ex)
        {
            return StorageError.MalformedResponse(200, ex.Message);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public async ValueTask<ObjectListOutcome> ListAllAsync(
        string objectPrefix,
        int maxKeys,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, maxKeys);
        var results = new List<ObjectSummary>(Math.Min(limit, 1000));
        string? continuationToken = null;
        var truncated = false;
        while (results.Count < limit)
        {
            var pageMax = Math.Min(1000, limit - results.Count);
            var pageOutcome = await ListPageAsync(
                new ObjectListOptions(Prefix: string.Empty, Delimiter: null, ContinuationToken: continuationToken, MaxKeys: pageMax),
                objectPrefix,
                cancellationToken).ConfigureAwait(false);
            var page = pageOutcome switch
            {
                ObjectListPage ok => ok,
                StorageError => null,
            };
            if (page is null)
            {
                return pageOutcome switch
                {
                    ObjectListPage => StorageError.MalformedResponse(0, "List failed."),
                    StorageError err => err,
                };
            }

            results.AddRange(page.Objects);
            truncated = page.IsTruncated;
            if (!page.IsTruncated || string.IsNullOrEmpty(page.NextContinuationToken))
            {
                break;
            }

            continuationToken = page.NextContinuationToken;
        }

        return new ObjectListResult(results, truncated);
    }

    public async ValueTask<MultipartStartOutcome> CreateMultipartUploadAsync(
        string key,
        string objectKey,
        string contentType,
        IReadOnlyDictionary<string, string>? metadata,
        bool useCrc32C,
        CancellationToken cancellationToken)
    {
        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        try
        {
            return await _multipart.CreateMultipartUploadAsync(key, objectKey, contentType, metadata, useCrc32C, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public async ValueTask<MultipartPartOutcome> UploadPartAsync(
        string objectKey,
        string uploadId,
        int partNumber,
        ReadOnlyMemory<byte> payload,
        bool computeCrc32C,
        CancellationToken cancellationToken)
    {
        using var deadline = _transport.CreateDeadline(_config.TransferTimeout, cancellationToken);
        try
        {
            return await _multipart.UploadPartAsync(objectKey, uploadId, partNumber, payload, computeCrc32C, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public async ValueTask<MultipartCompleteOutcome> CompleteMultipartUploadAsync(
        string key,
        string objectKey,
        string uploadId,
        IReadOnlyList<MultipartPartUploaded> parts,
        CancellationToken cancellationToken)
    {
        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        try
        {
            return await _multipart.CompleteMultipartUploadAsync(key, objectKey, uploadId, parts, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public async ValueTask<ObjectDeleteOutcome> AbortMultipartUploadAsync(
        string key,
        string objectKey,
        string uploadId,
        CancellationToken cancellationToken)
    {
        using var deadline = _transport.CreateDeadline(_config.RequestTimeout, cancellationToken);
        try
        {
            return await _multipart.AbortMultipartUploadAsync(key, objectKey, uploadId, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return StorageError.Timeout(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return StorageError.Transport(ex.Message);
        }
    }

    public void Dispose() => _transport.Dispose();

    private static ObjectHead ExtractHead(string key, HttpResponseMessage response)
    {
        ContentRangeInfo? contentRange = null;
        if (response.Content.Headers.TryGetValues("Content-Range", out var rangeValues)
            && rangeValues.FirstOrDefault() is { } rangeHeader
            && ContentRangeInfo.TryParse(rangeHeader, out var parsedRange))
        {
            contentRange = parsedRange;
        }

        return new ObjectHead(
            key,
            response.Content.Headers.ContentLength ?? 0,
            response.Content.Headers.ContentType?.ToString() ?? StorageStreams.DefaultContentType,
            S3HttpTransport.ReadETag(response),
            response.Content.Headers.LastModified,
            S3HttpTransport.ExtractMetadata(response),
            contentRange);
    }

    private static long ReadUnsatisfiableTotalLength(HttpResponseMessage response)
    {
        if (response.Content.Headers.TryGetValues("Content-Range", out var contentValues)
            && contentValues.FirstOrDefault() is { } contentRange
            && ContentRangeInfo.TryParseTotalLength(contentRange, out var totalFromContent))
        {
            return totalFromContent;
        }

        if (response.Headers.TryGetValues("Content-Range", out var headerValues)
            && headerValues.FirstOrDefault() is { } headerRange
            && ContentRangeInfo.TryParseTotalLength(headerRange, out var totalFromHeader))
        {
            return totalFromHeader;
        }

        return 0;
    }
}
