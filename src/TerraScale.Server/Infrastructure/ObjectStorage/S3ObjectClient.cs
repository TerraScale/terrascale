using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Xml;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public sealed class S3ObjectClient : IDisposable
{
    public const long SignedPayloadMaxBytes = 32L * 1024 * 1024;

    public const int MaxKeysPerPage = 1000;
    private const int MaxEmptyListPages = 16;

    private const int MaxErrorBodyBytes = 64 * 1024;
    private const string MetadataHeaderPrefix = "x-amz-meta-";

    private static readonly UriCreationOptions ExactUri = new() { DangerousDisablePathAndQueryCanonicalization = true };

    private readonly S3Config _config;
    private readonly TimeProvider _timeProvider;
    private readonly S3LocalBackend? _local;
    private readonly SigV4Signer? _signer;
    private readonly HttpClient? _http;

    public S3ObjectClient(S3Config config, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _config = config;
        _timeProvider = timeProvider;
        if (config.Mode == S3BackendMode.LocalDisk)
        {
            _local = new S3LocalBackend(config.LocalDirectory, config.Bucket, timeProvider);
        }
        else if (config.Mode == S3BackendMode.RemoteS3)
        {
            if (config.Endpoint is null)
            {
                throw new ArgumentException("Remote S3 mode requires an endpoint.", nameof(config));
            }

            _signer = new SigV4Signer(config.AccessKey, config.SecretKey, config.Region, timeProvider);
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(10),
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }
    }

    public S3BackendMode Mode => _config.Mode;

    public bool IsEnabled => _config.IsEnabled;

    public async ValueTask<S3PutOutcome> PutObjectAsync(
        string key,
        string filePath,
        string contentType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        if (Precheck(key) is { } invalid)
        {
            return invalid;
        }

        if (S3KeyRules.ValidateMetadata(metadata) is { } metadataReason)
        {
            return new S3Error(0, S3Error.InvalidMetadataCode, metadataReason);
        }

        if (!File.Exists(filePath))
        {
            return S3Error.Io($"Source file '{filePath}' does not exist.");
        }

        var objectKey = _config.ToObjectKey(key);
        var mediaType = NormalizeContentType(contentType);
        if (_local is not null)
        {
            try
            {
                await using var source = OpenRead(filePath);
                var outcome = await _local.PutStreamAsync(objectKey, source, mediaType, metadata, cancellationToken);
                return outcome switch
                {
                    S3ObjectPut put => put with { Key = key },
                    S3Error error => error,
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return S3Error.Io(ex.Message);
            }
        }

        using var deadline = new RequestDeadline(_config.TransferTimeout, _timeProvider, cancellationToken);
        try
        {
            var length = new FileInfo(filePath).Length;
            var payloadHash = length <= SignedPayloadMaxBytes
                ? await S3Streams.HashFileAsync(filePath, deadline.Token)
                : SigV4Signer.UnsignedPayload;
            await using var source = OpenRead(filePath);
            using var content = new StreamContent(source, S3Streams.BufferBytes);
            content.Headers.ContentLength = length;
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
            using var request = CreateRequest(HttpMethod.Put, objectKey, string.Empty);
            request.Content = content;
            AddMetadata(request, metadata);
            using var response = await SendAsync(request, payloadHash, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                return await ReadErrorAsync(response, deadline.Token);
            }

            return new S3ObjectPut(key, length, ReadETag(response), payloadHash == SigV4Signer.UnsignedPayload ? string.Empty : payloadHash);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return TimedOut(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            return Transport(ex);
        }
    }

    public async ValueTask<S3PutOutcome> PutBytesAsync(
        string key,
        ReadOnlyMemory<byte> bytes,
        string contentType,
        CancellationToken cancellationToken)
    {
        if (Precheck(key) is { } invalid)
        {
            return invalid;
        }

        var objectKey = _config.ToObjectKey(key);
        var mediaType = NormalizeContentType(contentType);
        if (_local is not null)
        {
            await using var source = new MemoryStream(bytes.ToArray(), writable: false);
            var outcome = await _local.PutStreamAsync(objectKey, source, mediaType, null, cancellationToken);
            return outcome switch
            {
                S3ObjectPut put => put with { Key = key },
                S3Error error => error,
            };
        }

        using var deadline = new RequestDeadline(_config.RequestTimeout, _timeProvider, cancellationToken);
        try
        {
            var payloadHash = SigV4Signer.HexSha256(bytes.Span);
            using var content = new ReadOnlyMemoryContent(bytes);
            content.Headers.ContentLength = bytes.Length;
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
            using var request = CreateRequest(HttpMethod.Put, objectKey, string.Empty);
            request.Content = content;
            using var response = await SendAsync(request, payloadHash, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                return await ReadErrorAsync(response, deadline.Token);
            }

            return new S3ObjectPut(key, bytes.Length, ReadETag(response), payloadHash);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return TimedOut(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Transport(ex);
        }
    }

    public async ValueTask<S3GetFileOutcome> GetObjectToFileAsync(
        string key,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (Precheck(key) is { } invalid)
        {
            return invalid;
        }

        var objectKey = _config.ToObjectKey(key);
        if (_local is not null)
        {
            var outcome = await _local.GetToFileAsync(objectKey, destinationPath, maxBytes, cancellationToken);
            return outcome switch
            {
                S3ObjectDownloaded downloaded => downloaded with { Key = key },
                S3NotFound => new S3NotFound(key),
                S3Error error => error,
            };
        }

        var destination = Path.GetFullPath(destinationPath);
        var tempPath = $"{destination}.{Ulid.NewUlid()}.tmp";
        using var deadline = new RequestDeadline(_config.TransferTimeout, _timeProvider, cancellationToken);
        try
        {
            using var request = CreateRequest(HttpMethod.Get, objectKey, string.Empty);
            using var response = await SendAsync(request, SigV4Signer.EmptyPayloadSha256, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                var error = await ReadErrorAsync(response, deadline.Token);
                return IsNotFound(error) ? new S3NotFound(key) : error;
            }

            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            {
                return S3Error.TooLarge(maxBytes);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            if (await S3Streams.CopyBoundedAsync(body, tempPath, maxBytes, deadline.Token) is not { } copied)
            {
                return S3Error.TooLarge(maxBytes);
            }

            File.Move(tempPath, destination, overwrite: true);
            return new S3ObjectDownloaded(key, destination, copied.SizeBytes, ReadETag(response), copied.Sha256);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return TimedOut(_config.TransferTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            return Transport(ex);
        }
        finally
        {
            S3Streams.DeleteQuietly(tempPath);
        }
    }

    public async ValueTask<S3GetBytesOutcome> GetBytesAsync(string key, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (Precheck(key) is { } invalid)
        {
            return invalid;
        }

        var objectKey = _config.ToObjectKey(key);
        if (_local is not null)
        {
            var outcome = await _local.GetBytesAsync(objectKey, maxBytes, cancellationToken);
            return outcome switch
            {
                S3ObjectBytes found => found with { Key = key },
                S3NotFound => new S3NotFound(key),
                S3Error error => error,
            };
        }

        using var deadline = new RequestDeadline(_config.RequestTimeout, _timeProvider, cancellationToken);
        try
        {
            using var request = CreateRequest(HttpMethod.Get, objectKey, string.Empty);
            using var response = await SendAsync(request, SigV4Signer.EmptyPayloadSha256, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                var error = await ReadErrorAsync(response, deadline.Token);
                return IsNotFound(error) ? new S3NotFound(key) : error;
            }

            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            {
                return S3Error.TooLarge(maxBytes);
            }

            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            if (await S3Streams.ReadBoundedAsync(body, maxBytes, deadline.Token) is not { } bytes)
            {
                return S3Error.TooLarge(maxBytes);
            }

            var mediaType = response.Content.Headers.ContentType?.ToString() ?? S3Streams.DefaultContentType;
            return new S3ObjectBytes(key, bytes, mediaType, ReadETag(response));
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return TimedOut(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Transport(ex);
        }
    }

    public async ValueTask<S3HeadOutcome> HeadObjectAsync(string key, CancellationToken cancellationToken)
    {
        if (Precheck(key) is { } invalid)
        {
            return invalid;
        }

        var objectKey = _config.ToObjectKey(key);
        if (_local is not null)
        {
            var outcome = await _local.HeadAsync(objectKey, cancellationToken);
            return outcome switch
            {
                S3ObjectMeta meta => meta with { Key = key },
                S3NotFound => new S3NotFound(key),
                S3Error error => error,
            };
        }

        using var deadline = new RequestDeadline(_config.RequestTimeout, _timeProvider, cancellationToken);
        try
        {
            using var request = CreateRequest(HttpMethod.Head, objectKey, string.Empty);
            using var response = await SendAsync(request, SigV4Signer.EmptyPayloadSha256, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new S3NotFound(key);
            }

            if (!response.IsSuccessStatusCode)
            {
                return await ReadErrorAsync(response, deadline.Token);
            }

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var header in response.Headers)
            {
                if (header.Key.StartsWith(MetadataHeaderPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    metadata[header.Key[MetadataHeaderPrefix.Length..].ToLowerInvariant()] = string.Join(',', header.Value);
                }
            }

            return new S3ObjectMeta(
                key,
                response.Content.Headers.ContentLength ?? 0,
                response.Content.Headers.ContentType?.ToString() ?? S3Streams.DefaultContentType,
                ReadETag(response),
                response.Content.Headers.LastModified,
                metadata);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return TimedOut(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Transport(ex);
        }
    }

    public async ValueTask<S3DeleteOutcome> DeleteObjectAsync(string key, CancellationToken cancellationToken)
    {
        if (Precheck(key) is { } invalid)
        {
            return invalid;
        }

        var objectKey = _config.ToObjectKey(key);
        if (_local is not null)
        {
            return _local.Delete(objectKey) switch
            {
                S3Deleted => new S3Deleted(key),
                S3Error error => error,
            };
        }

        using var deadline = new RequestDeadline(_config.RequestTimeout, _timeProvider, cancellationToken);
        try
        {
            using var request = CreateRequest(HttpMethod.Delete, objectKey, string.Empty);
            using var response = await SendAsync(request, SigV4Signer.EmptyPayloadSha256, deadline.Token);
            if (response.IsSuccessStatusCode)
            {
                return new S3Deleted(key);
            }

            var error = await ReadErrorAsync(response, deadline.Token);
            return IsNotFound(error) ? new S3Deleted(key) : error;
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return TimedOut(_config.RequestTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Transport(ex);
        }
    }

    public async ValueTask<S3ListOutcome> ListObjectsAsync(string prefix, int maxKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxKeys);
        if (!_config.IsEnabled)
        {
            return S3Error.Disabled;
        }

        if (S3KeyRules.ValidatePrefix(prefix) is { } reason)
        {
            return S3Error.InvalidKey(reason);
        }

        var objectPrefix = _config.ToObjectKey(prefix);
        if (_local is not null)
        {
            return _local.List(objectPrefix, maxKeys) switch
            {
                S3ObjectList list => new S3ObjectList(StripPrefix(list.Objects), list.IsTruncated),
                S3Error error => error,
            };
        }

        using var deadline = new RequestDeadline(_config.RequestTimeout, _timeProvider, cancellationToken);
        try
        {
            var collected = new List<S3ObjectSummary>();
            string? continuation = null;
            var truncated = false;
            var seenTokens = new HashSet<string>(StringComparer.Ordinal);
            var emptyPages = 0;
            while (collected.Count < maxKeys)
            {
                var pageSize = Math.Min(MaxKeysPerPage, maxKeys - collected.Count);
                using var request = CreateRequest(HttpMethod.Get, null, ListQuery(objectPrefix, pageSize, continuation));
                using var response = await SendAsync(request, SigV4Signer.EmptyPayloadSha256, deadline.Token);
                if (!response.IsSuccessStatusCode)
                {
                    return await ReadErrorAsync(response, deadline.Token);
                }

                await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
                var page = await S3Xml.ReadListPageAsync(body, deadline.Token);
                var remaining = maxKeys - collected.Count;
                collected.AddRange(page.Objects.Take(remaining));
                truncated = page.Objects.Count > remaining || (page.IsTruncated && page.NextContinuationToken is not null);
                if (!page.IsTruncated || page.NextContinuationToken is null)
                {
                    break;
                }

                emptyPages = page.Objects.Count == 0 ? emptyPages + 1 : 0;
                if (!seenTokens.Add(page.NextContinuationToken) || emptyPages > MaxEmptyListPages)
                {
                    return new S3Error(0, S3Error.MalformedResponseCode, "The S3 list pagination did not make progress.");
                }

                continuation = page.NextContinuationToken;
            }

            return new S3ObjectList(StripPrefix(collected), truncated);
        }
        catch (OperationCanceledException) when (deadline.Expired)
        {
            return TimedOut(_config.RequestTimeout);
        }
        catch (XmlException ex)
        {
            return new S3Error(0, S3Error.MalformedResponseCode, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Transport(ex);
        }
    }

    public Uri BuildObjectUri(string? objectKey, string query)
    {
        var endpoint = _config.Endpoint ?? throw new InvalidOperationException("Remote S3 endpoint is not configured.");
        var basePath = endpoint.AbsolutePath.TrimEnd('/');
        var encodedKey = objectKey is null ? string.Empty : SigV4Signer.UriEncode(objectKey, keepSlash: true);
        var port = endpoint.IsDefaultPort ? string.Empty : $":{endpoint.Port.ToString(CultureInfo.InvariantCulture)}";
        string authority;
        string path;
        if (_config.ForcePathStyle)
        {
            authority = $"{SigV4Signer.HostName(endpoint)}{port}";
            path = objectKey is null ? $"{basePath}/{_config.Bucket}" : $"{basePath}/{_config.Bucket}/{encodedKey}";
        }
        else
        {
            authority = $"{_config.Bucket}.{SigV4Signer.HostName(endpoint)}{port}";
            path = $"{basePath}/{encodedKey}";
        }

        var suffix = query.Length > 0 ? $"?{query}" : string.Empty;
        return new Uri($"{endpoint.Scheme}://{authority}{path}{suffix}", ExactUri);
    }

    public void Dispose() => _http?.Dispose();

    private static string ListQuery(string objectPrefix, int pageSize, string? continuation)
    {
        var query = $"list-type=2&max-keys={pageSize.ToString(CultureInfo.InvariantCulture)}";
        if (objectPrefix.Length > 0)
        {
            query += $"&prefix={SigV4Signer.UriEncode(objectPrefix, keepSlash: false)}";
        }

        if (continuation is not null)
        {
            query += $"&continuation-token={SigV4Signer.UriEncode(continuation, keepSlash: false)}";
        }

        return query;
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, S3Streams.BufferBytes, useAsync: true);

    private static string NormalizeContentType(string contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var parsed) ? parsed.ToString() : S3Streams.DefaultContentType;

    private static void AddMetadata(HttpRequestMessage request, IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
        {
            return;
        }

        foreach (var (name, value) in metadata)
        {
            request.Headers.TryAddWithoutValidation($"{MetadataHeaderPrefix}{name}", value);
        }
    }

    private static string ReadETag(HttpResponseMessage response) =>
        response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() ?? string.Empty : string.Empty;

    private static bool IsNotFound(S3Error error) =>
        error.StatusCode == (int)HttpStatusCode.NotFound && error.Code is "NoSuchKey" or "NotFound" or "Not Found" or "";

    private static S3Error TimedOut(TimeSpan limit) =>
        new(0, S3Error.TimeoutCode, $"Object storage request exceeded {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s.");

    private static S3Error Transport(Exception ex) => new(0, S3Error.TransportCode, ex.Message);

    private static async ValueTask<S3Error> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
        {
            var location = response.Headers.Location?.ToString() ?? "unknown";
            return new S3Error(status, S3Error.RedirectCode, $"Object storage redirected to {location}; check region and path style.");
        }

        byte[]? body = null;
        if (response.RequestMessage?.Method != HttpMethod.Head)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            body = await S3Streams.ReadBoundedAsync(stream, MaxErrorBodyBytes, cancellationToken);
        }

        var parsed = body is null ? null : S3Xml.ReadError(body);
        return parsed is { } error
            ? new S3Error(status, error.Code, error.Message)
            : new S3Error(status, response.ReasonPhrase ?? string.Empty, $"Object storage returned HTTP {status}.");
    }

    private S3Error? Precheck(string key)
    {
        if (!_config.IsEnabled)
        {
            return S3Error.Disabled;
        }

        return S3KeyRules.ValidateKey(key) is { } reason ? S3Error.InvalidKey(reason) : null;
    }

    private List<S3ObjectSummary> StripPrefix(IReadOnlyList<S3ObjectSummary> objects)
    {
        var result = new List<S3ObjectSummary>(objects.Count);
        foreach (var summary in objects)
        {
            result.Add(summary with { Key = _config.FromObjectKey(summary.Key) });
        }

        return result;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string? objectKey, string query) =>
        new(method, BuildObjectUri(objectKey, query));

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string payloadHash, CancellationToken cancellationToken)
    {
        var http = _http ?? throw new InvalidOperationException("Remote S3 client is not configured.");
        var signer = _signer ?? throw new InvalidOperationException("Remote S3 signer is not configured.");
        signer.Sign(request, payloadHash);
        return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private sealed class RequestDeadline : IDisposable
    {
        private readonly CancellationTokenSource _timeout;
        private readonly CancellationTokenSource _linked;
        private readonly CancellationToken _caller;

        public RequestDeadline(TimeSpan limit, TimeProvider timeProvider, CancellationToken caller)
        {
            _caller = caller;
            _timeout = new CancellationTokenSource(limit, timeProvider);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _timeout.Token);
        }

        public CancellationToken Token => _linked.Token;

        public bool Expired => _timeout.IsCancellationRequested && !_caller.IsCancellationRequested;

        public void Dispose()
        {
            _linked.Dispose();
            _timeout.Dispose();
        }
    }
}
