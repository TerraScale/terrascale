using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace TerraScale.Storage;

internal sealed class RemoteS3Backend : ObjectBackend, IDisposable
{
    public const int MaxBatchDeleteKeys = 1000;

    private readonly S3HttpTransport _transport;

    public LatencySnapshot? OperationLatency => _transport.Latency.Snapshot();
    private readonly S3MultipartTransfer _multipart;
    private readonly StorageConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ObjectUploadBudget? _uploads;

    public RemoteS3Backend(StorageConfig config, TimeProvider timeProvider, ObjectUploadBudget? uploads = null, HttpClient? httpClient = null)
    {
        _transport = new S3HttpTransport(config, timeProvider, httpClient);
        _multipart = new S3MultipartTransfer(_transport);
        _config = config;
        _timeProvider = timeProvider;
        _uploads = uploads;
    }

    public override ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        string objectKey,
        Stream content,
        ObjectPutOptions options,
        CancellationToken cancellationToken) =>
        UploadAsync(
            options.Upload,
            options.ContentLength ?? options.ExpectedBytes,
            (lease, token) => _multipart.PutStreamAsync(key, objectKey, content, options, lease, token),
            cancellationToken);

    public override ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string objectKey,
        string filePath,
        ObjectPutOptions options,
        CancellationToken cancellationToken) =>
        UploadAsync(
            options.Upload,
            new FileInfo(filePath) is { Exists: true } file ? file.Length : 0,
            (lease, token) => _multipart.PutFileAsync(key, objectKey, filePath, options, lease, token),
            cancellationToken);

    public override ValueTask<ObjectPutOutcome> PutBytesAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions options,
        CancellationToken cancellationToken) =>
        UploadAsync(
            options.Upload,
            payload.Length,
            (lease, token) => _multipart.PutMemoryAsync(key, objectKey, payload, options, lease, token),
            cancellationToken);

    public override ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        string objectKey,
        ObjectGetOptions options,
        CancellationToken cancellationToken) =>
        RunAsync<ObjectStreamOutcome>(
            token => _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                deadline => OpenReadCoreAsync(key, objectKey, options, deadline),
                token),
            static error => error,
            cancellationToken);

    public override ValueTask<ObjectBytesOutcome> GetBytesAsync(
        string key,
        string objectKey,
        long maxBytes,
        bool skipSidecar,
        CancellationToken cancellationToken) =>
        RunAsync<ObjectBytesOutcome>(
            token => _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                deadline => GetBytesCoreAsync(key, objectKey, maxBytes, deadline),
                token),
            static error => error,
            cancellationToken);

    public override ValueTask<ObjectHeadOutcome> HeadAsync(string key, string objectKey, CancellationToken cancellationToken) =>
        RunAsync<ObjectHeadOutcome>(
            token => _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                deadline => HeadCoreAsync(key, objectKey, deadline),
                token),
            static error => error,
            cancellationToken);

    public override ValueTask<ObjectDeleteOutcome> DeleteAsync(string key, string objectKey, CancellationToken cancellationToken) =>
        RunAsync<ObjectDeleteOutcome>(
            token => _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                deadline => DeleteCoreAsync(key, objectKey, deadline),
                token),
            static error => error,
            cancellationToken);

    public override ValueTask<BatchDeleteOutcome> DeleteBatchAsync(
        IReadOnlyList<(string Key, string ObjectKey)> items,
        CancellationToken cancellationToken) =>
        RunAsync<BatchDeleteOutcome>(
            token => DeleteBatchCoreAsync(items, token),
            static error => error,
            cancellationToken);

    public override ValueTask<ObjectListPageOutcome> ListPageAsync(
        ObjectListOptions options,
        string objectPrefix,
        CancellationToken cancellationToken) =>
        RunAsync<ObjectListPageOutcome>(
            token => _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                deadline => ListPageCoreAsync(options, objectPrefix, deadline),
                token),
            static error => error,
            cancellationToken);

    public override ValueTask<ObjectDeleteOutcome> AbortMultipartUploadAsync(
        string key,
        string objectKey,
        string uploadId,
        CancellationToken cancellationToken) =>
        RunAsync<ObjectDeleteOutcome>(
            token => _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                deadline => _multipart.AbortMultipartUploadAsync(key, objectKey, uploadId, deadline),
                token),
            static error => error,
            cancellationToken);

    public override bool TryGetRecentHealthy(TimeSpan maxAge, out DateTimeOffset checkedAt, out double latencyMs) =>
        _transport.TryGetRecentHealthy(maxAge, out checkedAt, out latencyMs);

    public void Dispose() => _transport.Dispose();

    private async ValueTask<ObjectPutOutcome> UploadAsync(
        ObjectUploadClass kind,
        long expectedBytes,
        Func<ObjectUploadLease, CancellationToken, ValueTask<ObjectPutOutcome>> upload,
        CancellationToken cancellationToken)
    {
        if (_uploads is not { } uploads)
        {
            return StorageError.UploadBudgetExhausted("Uploads need an upload budget, and this client has none.");
        }

        var admission = uploads.Admit(kind, expectedBytes);
        return admission switch
        {
            ObjectUploadLease lease => await UploadAdmittedAsync(lease, upload, cancellationToken).ConfigureAwait(false),
            StorageError refused => refused,
        };
    }

    private static async ValueTask<ObjectPutOutcome> UploadAdmittedAsync(
        ObjectUploadLease lease,
        Func<ObjectUploadLease, CancellationToken, ValueTask<ObjectPutOutcome>> upload,
        CancellationToken cancellationToken)
    {
        using (lease)
        {
            return await RunAsync<ObjectPutOutcome>(token => upload(lease, token), static error => error, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask<T> RunAsync<T>(
        Func<CancellationToken, ValueTask<T>> operation,
        Func<StorageError, T> fail,
        CancellationToken cancellationToken)
    {
        try
        {
            return await operation(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageTimeoutException ex)
        {
            return fail(StorageError.Timeout(ex.Limit));
        }
        catch (StorageLimitExceededException ex)
        {
            return fail(StorageError.TooLarge(ex.MaxBytes));
        }
        catch (XmlException ex)
        {
            return fail(StorageError.MalformedResponse(200, ex.Message));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return fail(StorageError.Transport(ex.Message));
        }
    }

    private async ValueTask<ObjectStreamOutcome> OpenReadCoreAsync(
        string key,
        string objectKey,
        ObjectGetOptions options,
        CancellationToken cancellationToken)
    {
        var exchange = await _transport.SendWithRetryAsync(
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
            cancellationToken).ConfigureAwait(false);
        var transferred = false;
        try
        {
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
                return new ObjectRangeNotSatisfiable(key, ReadUnsatisfiableTotalLength(response));
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
                return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(key) : error;
            }

            var head = ExtractHead(key, response);
            var validResponse = options.Range is { } requested
                ? response.StatusCode == HttpStatusCode.PartialContent
                    && head.ContentRange is { } actual
                    && actual.Start == requested.Start
                    && actual.End == Math.Min(requested.End ?? long.MaxValue, actual.TotalLength - 1)
                    && head.SizeBytes == actual.End - actual.Start + 1
                : response.StatusCode == HttpStatusCode.OK
                    && !response.Content.Headers.Contains("Content-Range")
                    && response.Content.Headers.ContentLength.HasValue;
            if (!validResponse)
            {
                return StorageError.MalformedResponse((int)response.StatusCode, "Object storage returned an invalid length or byte range.");
            }

            if (options.MaxBytes is { } maxBytes && head.SizeBytes > maxBytes)
            {
                return StorageError.TooLarge(maxBytes);
            }

            var rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            Stream wrapped = new IdleTimeoutStream(rawStream, options.IdleTimeout ?? _config.IdleReadTimeout, _timeProvider, leaveOpen: false);
            if (options.MaxBytes is { } bound)
            {
                wrapped = new BoundedReadStream(wrapped, bound, leaveOpen: false);
            }

            transferred = true;
            return new ObjectStreamReader(wrapped, head, exchange);
        }
        finally
        {
            if (!transferred)
            {
                exchange.Dispose();
            }
        }
    }

    private async ValueTask<ObjectBytesOutcome> GetBytesCoreAsync(
        string key,
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var exchange = await _transport.SendWithRetryAsync(
            () => _transport.CreateRequest(HttpMethod.Get, objectKey),
            SigV4Signer.EmptyPayloadSha256,
            cancellationToken).ConfigureAwait(false);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            var error = await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(key) : error;
        }

        if (response.Content.Headers.ContentLength is { } declared && (declared > maxBytes || declared > Array.MaxLength))
        {
            return StorageError.TooLarge(maxBytes);
        }

        await using var rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var timedStream = new IdleTimeoutStream(rawStream, _config.IdleReadTimeout, _timeProvider, leaveOpen: true);
        var bytes = await StorageStreams.ReadBoundedAsync(timedStream, maxBytes, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return StorageError.TooLarge(maxBytes);
        }

        var contentType = response.Content.Headers.ContentType?.ToString() ?? StorageStreams.DefaultContentType;
        return new ObjectBytes(key, bytes, contentType, S3HttpTransport.ReadETag(response));
    }

    private async ValueTask<ObjectHeadOutcome> HeadCoreAsync(string key, string objectKey, CancellationToken cancellationToken)
    {
        using var exchange = await _transport.SendWithRetryAsync(
            () => _transport.CreateRequest(HttpMethod.Head, objectKey),
            SigV4Signer.EmptyPayloadSha256,
            cancellationToken).ConfigureAwait(false);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            var error = await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            return S3HttpTransport.IsNotFound(error) ? new ObjectNotFound(key) : error;
        }

        return ExtractHead(key, response);
    }

    private async ValueTask<ObjectDeleteOutcome> DeleteCoreAsync(string key, string objectKey, CancellationToken cancellationToken)
    {
        using var exchange = await _transport.SendWithRetryAsync(
            () => _transport.CreateRequest(HttpMethod.Delete, objectKey),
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

    private async ValueTask<BatchDeleteOutcome> DeleteBatchCoreAsync(
        IReadOnlyList<(string Key, string ObjectKey)> items,
        CancellationToken cancellationToken)
    {
        var totalDeleted = 0;
        var failures = new List<BatchDeleteFailure>();
        for (var offset = 0; offset < items.Count; offset += MaxBatchDeleteKeys)
        {
            var count = Math.Min(MaxBatchDeleteKeys, items.Count - offset);
            var batch = new string[count];
            for (var i = 0; i < count; i++)
            {
                batch[i] = items[offset + i].ObjectKey;
            }

            var page = await _transport.WithDeadlineAsync(
                _config.RequestTimeout,
                token => DeleteBatchPageAsync(batch, token),
                cancellationToken).ConfigureAwait(false);
            var pageFailures = page switch
            {
                BatchDeleteResult ok => ok.Failures,
                StorageError => null,
            };
            if (pageFailures is null)
            {
                return page;
            }

            failures.AddRange(pageFailures);
            totalDeleted += Math.Max(0, count - pageFailures.Count);
        }

        return new BatchDeleteResult(totalDeleted, failures);
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Required by S3 DeleteObjects Content-MD5 header.")]
    private async ValueTask<BatchDeleteOutcome> DeleteBatchPageAsync(string[] objectKeys, CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(S3XmlCodec.BuildDeleteObjects(objectKeys));
        var payloadSha256 = SigV4Signer.HexSha256(payload);
        var contentMd5 = MD5.HashData(payload);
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
            cancellationToken).ConfigureAwait(false);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var parsed = await S3XmlCodec.ReadDeleteResultAsync(stream, cancellationToken).ConfigureAwait(false);
        var failures = new BatchDeleteFailure[parsed.Failures.Count];
        for (var i = 0; i < failures.Length; i++)
        {
            var failure = parsed.Failures[i];
            failures[i] = failure with { Key = _config.FromObjectKey(failure.Key) };
        }

        return new BatchDeleteResult(objectKeys.Length - failures.Length, failures);
    }

    private async ValueTask<ObjectListPageOutcome> ListPageCoreAsync(
        ObjectListOptions options,
        string objectPrefix,
        CancellationToken cancellationToken)
    {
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

        var listQuery = query.ToString();
        using var exchange = await _transport.SendWithRetryAsync(
            () => _transport.CreateRequest(HttpMethod.Get, objectKey: null, query: listQuery),
            SigV4Signer.EmptyPayloadSha256,
            cancellationToken).ConfigureAwait(false);
        var response = exchange.Response;
        if (!response.IsSuccessStatusCode)
        {
            return await S3HttpTransport.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var rawPage = await S3XmlCodec.ReadListPageAsync(stream, cancellationToken).ConfigureAwait(false);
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
