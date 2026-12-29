using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

namespace TerraScale.Storage;

internal sealed class S3HttpTransport : IDisposable
{
    public const int MaxAttempts = 4;

    public const int MaxErrorBodyBytes = 64 * 1024;

    private const string MetadataHeaderPrefix = "x-amz-meta-";

    private const string RequestTimeoutErrorCode = "RequestTimeout";

    private static readonly UriCreationOptions ExactUri = new() { DangerousDisablePathAndQueryCanonicalization = true };

    private static readonly TimeSpan RetryBaseDelay = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan RetryMaxDelay = TimeSpan.FromSeconds(5);

    private readonly StorageConfig _config;
    private readonly HttpClient _http;
    private readonly SigV4Signer _signer;
    private readonly TimeProvider _timeProvider;
    private readonly bool _ownsHttpClient;
    private readonly Lock _healthLock = new();
    private DateTimeOffset _lastHealthyAt = DateTimeOffset.MinValue;
    private double _lastHealthyLatencyMs;

    public S3HttpTransport(StorageConfig config, TimeProvider timeProvider, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (config.Mode != StorageBackendMode.RemoteS3 || config.Endpoint is null)
        {
            throw new ArgumentException("Remote S3 configuration with a valid endpoint is required.", nameof(config));
        }

        _config = config;
        _timeProvider = timeProvider;
        Latency = new LatencyWindow(TimeSpan.FromMinutes(5), 2048, timeProvider);
        _signer = new SigV4Signer(config.AccessKey, config.SecretKey, config.Region, config.SessionToken, timeProvider);
        if (httpClient is null)
        {
            _http = new HttpClient(CreateDefaultHandler(), disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttpClient = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
    }

    public StorageConfig Config => _config;

    public LatencyWindow Latency { get; }

    public TimeProvider TimeProvider => _timeProvider;

    public static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxConnectionsPerServer = 64,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        EnableMultipleHttp2Connections = true,
        Expect100ContinueTimeout = TimeSpan.Zero,
    };

    public bool TryGetRecentHealthy(TimeSpan maxAge, out DateTimeOffset checkedAt, out double latencyMs)
    {
        if (maxAge > TimeSpan.Zero)
        {
            var now = _timeProvider.GetUtcNow();
            lock (_healthLock)
            {
                if (_lastHealthyAt != DateTimeOffset.MinValue && now - _lastHealthyAt < maxAge)
                {
                    checkedAt = _lastHealthyAt;
                    latencyMs = _lastHealthyLatencyMs;
                    return true;
                }
            }
        }

        checkedAt = default;
        latencyMs = 0;
        return false;
    }

    public static bool IsRetryableStatus(int statusCode) =>
        statusCode is 408 or 429 or 500 or 502 or 503 or 504;

    public static TimeSpan NextDecorrelatedDelay(TimeSpan previousDelay)
    {
        var baseMs = RetryBaseDelay.TotalMilliseconds;
        var capMs = RetryMaxDelay.TotalMilliseconds;
        var ceilingMs = Math.Min(capMs, Math.Max(baseMs, previousDelay.TotalMilliseconds * 3.0));
        var delayMs = baseMs + (Random.Shared.NextDouble() * (ceilingMs - baseMs));
        return TimeSpan.FromMilliseconds(delayMs);
    }

    public Uri BuildObjectUri(string? objectKey, string query = "")
    {
        var endpoint = _config.Endpoint ?? throw new InvalidOperationException("Remote S3 endpoint is not configured.");
        var encodedKey = string.IsNullOrEmpty(objectKey) ? string.Empty : SigV4Signer.UriEncode(objectKey, keepSlash: true);
        var basePath = endpoint.AbsolutePath.TrimEnd('/');
        var builder = new StringBuilder(128);
        builder.Append(endpoint.Scheme).Append("://");
        if (_config.ForcePathStyle)
        {
            builder.Append(SigV4Signer.HostHeader(endpoint));
            if (basePath.Length > 0)
            {
                builder.Append(basePath);
            }

            builder.Append('/').Append(SigV4Signer.UriEncode(_config.Bucket, keepSlash: false));
            if (encodedKey.Length > 0)
            {
                builder.Append('/').Append(encodedKey);
            }
        }
        else
        {
            builder.Append(_config.Bucket).Append('.').Append(SigV4Signer.HostHeader(endpoint));
            if (basePath.Length > 0)
            {
                builder.Append(basePath);
            }

            builder.Append('/').Append(encodedKey);
        }

        if (query.Length > 0)
        {
            builder.Append('?').Append(query);
        }

        return new Uri(builder.ToString(), ExactUri);
    }

    public HttpRequestMessage CreateRequest(HttpMethod method, string? objectKey, string query = "") =>
        new(method, BuildObjectUri(objectKey, query));

    public async ValueTask<T> WithDeadlineAsync<T>(
        TimeSpan limit,
        Func<CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using var timeout = new CancellationTokenSource(limit, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await operation(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new StorageTimeoutException(
                limit,
                $"Object storage request exceeded {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s.",
                ex);
        }
    }

    public async ValueTask<S3Exchange> SendWithRetryAsync(
        Func<HttpRequestMessage> createRequest,
        string payloadHash,
        CancellationToken cancellationToken)
    {
        var sent = await SendAsync(createRequest, payloadHash, null, retryAfterSend: true, cancellationToken).ConfigureAwait(false);
        return sent switch
        {
            S3Exchange exchange => exchange,
            StorageError => throw new UnreachableException("Only uploads are metered."),
        };
    }

    public ValueTask<S3SendOutcome> UploadWithRetryAsync(
        Func<HttpRequestMessage> createRequest,
        string payloadHash,
        UploadCharge charge,
        CancellationToken cancellationToken,
        bool retryAfterSend = true) =>
        SendAsync(createRequest, payloadHash, charge, retryAfterSend, cancellationToken);

    private async ValueTask<S3SendOutcome> SendAsync(
        Func<HttpRequestMessage> createRequest,
        string payloadHash,
        UploadCharge? charge,
        bool retryAfterSend,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createRequest);
        var previousDelay = RetryBaseDelay;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (charge is { } metered && metered.Lease.Charge(metered.Bytes, metered.Finalizing) is { } refused)
            {
                return refused;
            }

            var request = createRequest();
            HttpResponseMessage response;
            try
            {
                _signer.Sign(request, payloadHash);
                var sent = _timeProvider.GetTimestamp();
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                var elapsedMs = _timeProvider.GetElapsedTime(sent).TotalMilliseconds;
                Latency.Record(elapsedMs);
                RecordPassiveHealth(response.StatusCode, elapsedMs);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                && (retryAfterSend || NeverSent(ex))
                && attempt < MaxAttempts
                && !cancellationToken.IsCancellationRequested)
            {
                request.Dispose();
                RefundUnsent(charge, ex);
                previousDelay = NextDecorrelatedDelay(previousDelay);
                await Task.Delay(previousDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex)
            {
                request.Dispose();
                RefundUnsent(charge, ex);
                throw;
            }

            var exchange = new S3Exchange(request, response);
            bool retry;
            try
            {
                retry = attempt < MaxAttempts
                    && (IsRetryableStatus((int)response.StatusCode)
                        || await IsRequestTimeoutErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }
            catch
            {
                exchange.Dispose();
                throw;
            }

            if (!retry)
            {
                return exchange;
            }

            var hinted = RetryAfter(response);
            var delay = hinted is { } value && value > TimeSpan.Zero
                ? TimeSpan.FromTicks(Math.Min(value.Ticks, RetryMaxDelay.Ticks))
                : NextDecorrelatedDelay(previousDelay);
            previousDelay = delay;
            exchange.Dispose();
            await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private void RecordPassiveHealth(HttpStatusCode statusCode, double elapsedMs)
    {
        if ((int)statusCode is not ((>= 200 and < 300) or 304 or 404 or 412 or 416))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        lock (_healthLock)
        {
            if (now >= _lastHealthyAt)
            {
                _lastHealthyAt = now;
                _lastHealthyLatencyMs = elapsedMs;
            }
        }
    }

    private static void RefundUnsent(UploadCharge? charge, Exception exception)
    {
        if (charge is { } metered && NeverSent(exception))
        {
            metered.Lease.Refund(metered.Bytes);
        }
    }

    private static bool NeverSent(Exception exception) =>
        exception is HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError
                or HttpRequestError.ConnectionError
                or HttpRequestError.SecureConnectionError,
        };

    public static string ReadETag(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() ?? string.Empty : string.Empty;
    }

    public static bool IsNotFound(StorageError error) =>
        error.StatusCode == (int)HttpStatusCode.NotFound && error.Code is "NoSuchKey" or "NotFound" or "Not Found" or "";

    public static async ValueTask<StorageError> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
        {
            var location = response.Headers.Location?.ToString() ?? "unknown";
            return new StorageError(status, StorageError.RedirectCode, $"Object storage redirected to {location}; check region and path style.");
        }

        byte[]? body = null;
        if (response.RequestMessage?.Method != HttpMethod.Head)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            body = await StorageStreams.ReadBoundedAsync(stream, MaxErrorBodyBytes, cancellationToken).ConfigureAwait(false);
        }

        var parsed = body is null ? null : S3XmlCodec.ReadError(body);
        return parsed is { } error
            ? new StorageError(status, error.Code, error.Message)
            : new StorageError(status, response.ReasonPhrase ?? string.Empty, $"Object storage returned HTTP {status.ToString(CultureInfo.InvariantCulture)}.");
    }

    public static void ApplyMetadataHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? metadata)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (metadata is null || metadata.Count == 0)
        {
            return;
        }

        foreach (var (name, value) in metadata)
        {
            request.Headers.TryAddWithoutValidation($"{MetadataHeaderPrefix}{name}", value);
        }
    }

    public static Dictionary<string, string> ExtractMetadata(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in response.Headers)
        {
            if (header.Key.StartsWith(MetadataHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var key = header.Key[MetadataHeaderPrefix.Length..].ToLowerInvariant();
                metadata[key] = string.Join(',', header.Value);
            }
        }

        return metadata;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }

    private static async ValueTask<bool> IsRequestTimeoutErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.BadRequest || response.RequestMessage?.Method == HttpMethod.Head)
        {
            return false;
        }

        await response.Content.LoadIntoBufferAsync(MaxErrorBodyBytes, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return S3XmlCodec.ReadError(body) is { Code: RequestTimeoutErrorCode };
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        return header?.Date is { } date ? date - _timeProvider.GetUtcNow() : null;
    }

    public readonly record struct UploadCharge(ObjectUploadLease Lease, long Bytes, bool Finalizing = false);

    public readonly union S3SendOutcome(S3Exchange, StorageError);

    public sealed class S3Exchange(HttpRequestMessage request, HttpResponseMessage response) : IDisposable
    {
        public HttpResponseMessage Response { get; } = response;

        public void Dispose()
        {
            Response.Dispose();
            request.Dispose();
        }
    }
}
