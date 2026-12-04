using System.Globalization;
using System.Net;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public sealed partial class S3ObjectClient
{
    public const int MaxAttempts = 4;

    private static readonly TimeSpan RetryBaseDelay = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan RetryMaxDelay = TimeSpan.FromSeconds(5);

    public static bool IsRetryableStatus(int statusCode) =>
        statusCode is 429 or 500 or 502 or 503 or 504;

    public static TimeSpan RetryDelay(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 10);
        var ceiling = Math.Min(RetryMaxDelay.TotalMilliseconds, RetryBaseDelay.TotalMilliseconds * Math.Pow(2, exponent));
        var jittered = (ceiling / 2) + (Random.Shared.NextDouble() * ceiling / 2);
        return TimeSpan.FromMilliseconds(jittered);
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

    private HttpRequestMessage CreateRequest(HttpMethod method, string? objectKey, string query) =>
        new(method, BuildObjectUri(objectKey, query));

    private async ValueTask<S3Exchange> SendWithRetryAsync(
        Func<HttpRequestMessage> createRequest,
        string payloadHash,
        CancellationToken cancellationToken)
    {
        var http = _http ?? throw new InvalidOperationException("Remote S3 client is not configured.");
        var signer = _signer ?? throw new InvalidOperationException("Remote S3 signer is not configured.");
        for (var attempt = 1; ; attempt++)
        {
            var request = createRequest();
            HttpResponseMessage response;
            try
            {
                signer.Sign(request, payloadHash);
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && attempt < MaxAttempts && !cancellationToken.IsCancellationRequested)
            {
                request.Dispose();
                await Task.Delay(RetryDelay(attempt), _timeProvider, cancellationToken);
                continue;
            }
            catch
            {
                request.Dispose();
                throw;
            }

            if (attempt < MaxAttempts && IsRetryableStatus((int)response.StatusCode))
            {
                var delay = RetryAfter(response) is { } hinted && hinted > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Min(hinted.Ticks, RetryMaxDelay.Ticks))
                    : RetryDelay(attempt);
                response.Dispose();
                request.Dispose();
                await Task.Delay(delay, _timeProvider, cancellationToken);
                continue;
            }

            return new S3Exchange(request, response);
        }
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

    private sealed class S3Exchange(HttpRequestMessage request, HttpResponseMessage response) : IDisposable
    {
        public HttpResponseMessage Response { get; } = response;

        public void Dispose()
        {
            Response.Dispose();
            request.Dispose();
        }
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
