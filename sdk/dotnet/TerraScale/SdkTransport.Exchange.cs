using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal sealed class SdkResponse(HttpResponseMessage message, PooledBufferWriter? body) : IDisposable
{
    public HttpResponseMessage Message { get; } = message;

    public PooledBufferWriter? Body { get; } = body;

    public void Dispose()
    {
        Body?.Dispose();
        Message.Dispose();
    }
}

internal readonly union HttpExchangeOutcome(SdkResponse, ApiFailure);

internal sealed partial class SdkTransport
{
    private const int MaxPlainErrorLength = 512;

    private const int MaxErrorBodyBytes = 64 * 1024;

    private const int MaxPresizedBody = 4 * 1024 * 1024;

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(2);

    private static readonly MediaTypeWithQualityHeaderValue JsonAccept = new(JsonMediaType);

    private static readonly MediaTypeWithQualityHeaderValue AnyAccept = new("*/*");

    private static readonly MediaTypeWithQualityHeaderValue EventStreamAccept = new(CollectionClient.EventStreamMediaType);

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private async Task<HttpExchangeOutcome> ExchangeAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        string accept,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        SdkCall call,
        SdkDeadline deadline,
        bool buffered,
        CancellationToken cancellationToken)
    {
        var write = SdkRedirects.IsWrite(method, path);
        content ??= write ? new ByteArrayContent([]) : null;
        var body = content is not null && call.Duration == SdkDuration.Long ? new ProgressContent(content, deadline) : content;
        var completion = method == HttpMethod.Head ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;
        var attempts = call.Replayable ? policy.MaxAttempts : 1;
        var authorized = HasHeader(headers, "Authorization") || HasHeader(session.Headers, "Authorization");
        var dbKey = RegionHintCache.DatabaseRouteKey(path);
        var forwardBookmark = session.ForwardBookmarks && !IsGlobalNonReplicatedRoute(path);
        var activeBookmark = forwardBookmark ? session.Bookmarks.CurrentFor(dbKey, timeProvider) : null;
        var hasBookmark = activeBookmark is not null
            || HasHeader(headers, CausalBookmark.HeaderName)
            || HasHeader(session.Headers, CausalBookmark.HeaderName);
        var canUseEdgeReadToken = !authorized && !hasBookmark && !session.ExclusiveToken;
        string? readProjectKey = null;
        var readProjectKeyResolved = false;
        var reauthorized = false;
        var edgeTokenFailed = false;
        var pinFallback = false;
        string? renewed = null;
        for (var attempt = 1; ; attempt++)
        {
            Uri? pinnedOrigin = null;
            if (!pinFallback && regionHints is { HasEntries: true } && dbKey is not null)
            {
                pinnedOrigin = regionHints.TryGet(dbKey, timeProvider);
            }
            var origin = pinnedOrigin ?? baseAddress;
            var requestPath = path;
            string? usedEdgeToken = null;
            var resolved = renewed is { } fresh ? (SdkBearerOutcome)new SdkBearer(fresh, Provided: true) : await BearerAsync(authorized, cancellationToken).ConfigureAwait(false);
            var (bearer, unavailable) = Split(resolved);
            if (unavailable is { } failure)
            {
                return (ApiFailure)failure;
            }
            var credential = bearer.Token;
            if (!edgeTokenFailed && renewed is null && canUseEdgeReadToken && session.ReadTokens.HasEntries)
            {
                if (!readProjectKeyResolved)
                {
                    readProjectKey = EdgeReadTokenCache.EligibleReadProjectKey(method, path);
                    readProjectKeyResolved = true;
                }
                if (readProjectKey is not null && session.ReadTokens.TryGet(readProjectKey, credential, timeProvider) is { } cachedReadToken)
                {
                    usedEdgeToken = cachedReadToken.Token;
                    if (readProjectKey.Length == 0)
                    {
                        requestPath = $"projects/{Uri.EscapeDataString(cachedReadToken.ProjectId)}/{path.TrimStart('/')}";
                    }
                    bearer = new SdkBearer(cachedReadToken.Token, Provided: false);
                }
            }
            using var request = CreateRequest(method, origin, requestPath, body, accept, headers, bearer.Token, activeBookmark);
            var sent = request.RequestUri!;
            var credentialed = request.Headers.Authorization is not null;
            request.Options.Set(ReadRedirectHandler.KeepAddress, write);
            HttpResponseMessage? response = null;
            try
            {
                deadline.Touch();
                response = await httpClient.SendAsync(request, completion, deadline.Token).ConfigureAwait(false);
                if (write && SdkRedirects.FailureOf(request, method, sent, credentialed, requestPath, response) is { } redirected)
                {
                    response.Dispose();
                    return redirected;
                }
                ObserveBookmarks(response, dbKey);
                ObserveAffinity(method, response);
                if (regionHints is not null && dbKey is not null && response.Headers.NonValidated.TryGetValues(EdgeHeaders.Regions, out var regionValues))
                {
                    foreach (var value in regionValues)
                    {
                        regionHints.Observe(dbKey, value, timeProvider);
                    }
                }
                if (response.IsSuccessStatusCode && !authorized && !session.ExclusiveToken)
                {
                    ObserveReadToken(response, path, credential);
                }
                deadline.Touch();
                if (pinnedOrigin is not null && dbKey is not null && regionHints is not null && (int)response.StatusCode >= 500)
                {
                    regionHints.Evict(dbKey, pinnedOrigin);
                    pinFallback = true;
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized && usedEdgeToken is not null && readProjectKey is not null && call.Replayable)
                {
                    session.ReadTokens.Evict(readProjectKey, usedEdgeToken);
                    edgeTokenFailed = true;
                    response.Dispose();
                    attempt--;
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized && bearer.Provided && call.Replayable && !reauthorized && session.Tokens is { } tokens)
                {
                    reauthorized = true;
                    if (await tokens.RenewAsync(bearer.Token, cancellationToken).ConfigureAwait(false) is { } next)
                    {
                        response.Dispose();
                        renewed = next;
                        attempt--;
                        continue;
                    }
                }
                var fallback = pinnedOrigin is not null && pinFallback;
                if (attempt < attempts && RetryDelay(response, call, attempt, fallback) is { } wait && deadline.Allows(wait))
                {
                    var rejected = await ReadFailureAsync(response, call, deadline, cancellationToken).ConfigureAwait(false);
                    response.Dispose();
                    if (!MayRepeat(call, rejected) || !deadline.Allows(wait))
                    {
                        return rejected;
                    }
                    await Task.Delay(wait, timeProvider, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var buffer = buffered && response.IsSuccessStatusCode ? await BufferAsync(response, deadline).ConfigureAwait(false) : null;
                return new SdkResponse(response, buffer);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                response?.Dispose();
                var timedOut = deadline.TimedOut;
                pinFallback |= EvictPin(dbKey, pinnedOrigin);
                if (call.Idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                var target = $"{method} {request.RequestUri}";
                var message = timedOut
                    ? $"{target} {deadline.Describe()}."
                    : string.Create(CultureInfo.InvariantCulture, $"{target} exceeded HttpClient.Timeout ({httpClient.Timeout.TotalSeconds:0.###}s).");
                return (ApiFailure)new RequestTimedOut(message, !call.Idempotent);
            }
            catch (OperationCanceledException)
            {
                response?.Dispose();
                throw;
            }
            catch (HttpRequestException ex) when (NeverSent(ex) && response is null)
            {
                pinFallback |= EvictPin(dbKey, pinnedOrigin);
                if (attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return (ApiFailure)new TransportFailure($"{method} {request.RequestUri} could not connect: {ex.Message}");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                response?.Dispose();
                pinFallback |= EvictPin(dbKey, pinnedOrigin);
                if (call.Idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return (ApiFailure)new TransportFailure($"{method} {request.RequestUri} failed: {ex.Message}", !call.Idempotent);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                response?.Dispose();
                if (call.Idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return (ApiFailure)new TransportFailure($"{method} {request.RequestUri} failed inside the HTTP handler: {ex.GetType().Name}: {ex.Message}", !call.Idempotent) { Code = ApiErrorCodes.CallbackPanicked };
            }
            finally
            {
                request.Content = null;
            }
        }
    }

    private async Task<TOutcome> StreamAsync<TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        string accept,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        bool allowNotModified,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        var call = SdkOperations.Classify(method, path, headers, content, stream: true);
        var deadline = Deadline(call, cancellationToken);
        var handedOff = false;
        try
        {
            var exchange = await ExchangeAsync(method, path, content, accept, headers, call, deadline, buffered: false, cancellationToken).ConfigureAwait(false);
            var opened = exchange switch
            {
                SdkResponse response => await OpenStreamAsync(response.Message, call, deadline, accept, onSuccess, allowNotModified, cancellationToken).ConfigureAwait(false),
                ApiFailure failure => (TOutcome.FromFailure(failure), false),
            };
            handedOff = opened.Item2;
            return opened.Item1;
        }
        finally
        {
            if (!handedOff)
            {
                deadline.Dispose();
            }
        }
    }

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        Uri origin,
        string path,
        HttpContent? content,
        string accept,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? token,
        string? bookmark)
    {
        var request = new HttpRequestMessage(method, new Uri(origin, path)) { Content = content };
        request.Headers.Accept.Add(AcceptHeader(accept));
        if (token is { Length: > 0 } bearer)
        {
            request.Headers.Authorization = session.BearerHeader(bearer);
        }
        if (bookmark is { Length: > 0 })
        {
            request.Headers.TryAddWithoutValidation(CausalBookmark.HeaderName, bookmark);
        }
        if (session.Affinity.Current(timeProvider) is { } affinity)
        {
            request.Headers.TryAddWithoutValidation(EdgeHeaders.Affinity, affinity);
        }
        if (session.Headers.Count > 0)
        {
            ApplyHeaders(request, session.Headers);
        }
        if (headers.Count > 0)
        {
            ApplyHeaders(request, headers);
        }
        return request;
    }

    private static MediaTypeWithQualityHeaderValue AcceptHeader(string accept)
    {
        if (string.Equals(accept, JsonMediaType, StringComparison.Ordinal))
        {
            return JsonAccept;
        }
        if (string.Equals(accept, "*/*", StringComparison.Ordinal))
        {
            return AnyAccept;
        }
        if (string.Equals(accept, CollectionClient.EventStreamMediaType, StringComparison.Ordinal))
        {
            return EventStreamAccept;
        }
        return new MediaTypeWithQualityHeaderValue(accept);
    }

    private static bool IsGlobalNonReplicatedRoute(string path)
    {
        if (path.Length > 0 && path[0] == 'p')
        {
            return false;
        }
        var route = path.AsSpan();
        var queryIndex = route.IndexOf('?');
        if (queryIndex >= 0)
        {
            route = route[..queryIndex];
        }
        route = route.Trim('/');
        return route.SequenceEqual("discovery")
            || route.SequenceEqual("health")
            || route.SequenceEqual("ready")
            || route.SequenceEqual("regions");
    }

    private ValueTask<SdkBearerOutcome> BearerAsync(bool authorized, CancellationToken cancellationToken)
    {
        if (authorized)
        {
            return ValueTask.FromResult<SdkBearerOutcome>(new SdkBearer(null, Provided: false));
        }
        if (session.Token is { Length: > 0 } token)
        {
            return ValueTask.FromResult<SdkBearerOutcome>(new SdkBearer(token, Provided: false));
        }
        return session.Tokens is { } tokens
            ? tokens.GetAsync(cancellationToken)
            : ValueTask.FromResult<SdkBearerOutcome>(new SdkBearer(null, Provided: false));
    }

    private static (SdkBearer Bearer, TransportFailure? Failure) Split(SdkBearerOutcome outcome) => outcome switch
    {
        SdkBearer bearer => (bearer, null),
        TransportFailure failure => (default, failure),
    };

    private static bool HasHeader(IReadOnlyList<KeyValuePair<string, string>> headers, string targetName)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            var (name, value) = headers[i];
            if (string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase) && value.Length > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            var (name, value) = headers[i];
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private void ObserveBookmarks(HttpResponseMessage response, string? scope)
    {
        if (response.Headers.NonValidated.TryGetValues(CausalBookmark.HeaderName, out var values))
        {
            foreach (var value in values)
            {
                session.Bookmarks.Observe(value, scope, timeProvider);
            }
        }

        if (response.Headers.NonValidated.TryGetValues(CausalBookmark.StatusHeaderName, out var statuses))
        {
            foreach (var status in statuses)
            {
                session.Bookmarks.ObserveStatus(status);
            }
        }
    }

    private void ObserveAffinity(HttpMethod method, HttpResponseMessage response)
    {
        if (Unsafe(method) && response.Headers.NonValidated.TryGetValues(EdgeHeaders.Affinity, out var values))
        {
            foreach (var value in values)
            {
                session.Affinity.Observe(value);
            }
        }
    }

    private void ObserveReadToken(HttpResponseMessage response, string path, string? credential)
    {
        if (response.Headers.NonValidated.TryGetValues(EdgeHeaders.ReadToken, out var values))
        {
            var inferredProject = EdgeReadTokenCache.IsInferredProjectPath(path);
            foreach (var value in values)
            {
                session.ReadTokens.Observe(value, inferredProject, credential, timeProvider);
            }
        }
    }

    private bool EvictPin(string? dbKey, Uri? pinnedOrigin)
    {
        if (pinnedOrigin is null || dbKey is null || regionHints is null)
        {
            return false;
        }

        regionHints.Evict(dbKey, pinnedOrigin);
        return true;
    }

    private static bool Unsafe(HttpMethod method) =>
        method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Patch || method == HttpMethod.Delete;

    private static bool NeverSent(HttpRequestException exception) =>
        exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError
        || exception is
        {
            HttpRequestError: HttpRequestError.ConnectionError,
            InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostUnreachable or SocketError.NetworkUnreachable },
        };

    private static bool MayRepeat(SdkCall call, ApiFailure rejected) =>
        !ApiFailureExtensions.NeverRetryable(rejected.Code)
        && (call.Idempotent || rejected is RateLimited || ApiFailureExtensions.NothingStored(rejected.Code));

    private TimeSpan? RetryDelay(HttpResponseMessage response, SdkCall call, int attempt, bool fallback)
    {
        var status = (int)response.StatusCode;
        if (status is not (429 or 503) && !(call.Idempotent && (fallback || status is 502 or 504)))
        {
            return null;
        }
        if (RetryAfter(response) is { } after)
        {
            return after <= MaxRetryAfter ? after : null;
        }
        return fallback ? TimeSpan.Zero : Jitter(attempt);
    }

    private async Task<bool> BackoffAsync(int attempt, SdkDeadline deadline, CancellationToken cancellationToken)
    {
        var delay = Jitter(attempt);
        if (!deadline.Allows(delay))
        {
            return false;
        }
        await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static TimeSpan Jitter(int attempt)
    {
        var ceiling = Math.Min(MaxRetryDelay.TotalMilliseconds, BaseRetryDelay.TotalMilliseconds * Math.Pow(2, Math.Clamp(attempt - 1, 0, 16)));
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * ceiling);
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } retry)
        {
            return null;
        }
        if (retry.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }
        if (retry.Date is { } date)
        {
            var remaining = date - timeProvider.GetUtcNow();
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }
        return null;
    }

    private static async Task<PooledBufferWriter> BufferAsync(HttpResponseMessage response, SdkDeadline deadline)
    {
        var buffer = new PooledBufferWriter(InitialBodyCapacity(response));
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.GetMemory(1), deadline.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return buffer;
                    }
                    buffer.Advance(read);
                    deadline.Touch();
                }
            }
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static int InitialBodyCapacity(HttpResponseMessage response) =>
        response.Content.Headers.ContentLength is { } length and > 0 and <= MaxPresizedBody
            ? (int)length + 1
            : PooledBufferWriter.DefaultCapacity * 8;

    private Task<TOutcome> ReadJsonAsync<TBody, TOutcome>(
        SdkResponse response,
        SdkCall call,
        SdkDeadline deadline,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        ReadRawAsync<TOutcome>(response, call, deadline, (utf8, message) => DeserializeBody(utf8, message, responseType, onSuccess), cancellationToken);

    private static TOutcome DeserializeBody<TBody, TOutcome>(
        ReadOnlyMemory<byte> utf8,
        HttpResponseMessage response,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, HttpResponseMessage, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome> =>
        JsonSerializer.Deserialize(utf8.Span, responseType) is { } value
            ? onSuccess(value, response)
            : TOutcome.FromFailure(EmptyBody(response));

    private static UnexpectedResponse EmptyBody(HttpResponseMessage response) =>
        new((int)response.StatusCode, ApiErrorCodes.EmptyResponse, "The response body was null.", RequestIdOf(response));

    private async Task<TOutcome> ReadRawAsync<TOutcome>(
        SdkResponse response,
        SdkCall call,
        SdkDeadline deadline,
        Func<ReadOnlyMemory<byte>, HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using (response)
        {
            var message = response.Message;
            if (!message.IsSuccessStatusCode || response.Body is not { } buffer)
            {
                return TOutcome.FromFailure(await ReadFailureAsync(message, call, deadline, cancellationToken).ConfigureAwait(false));
            }
            var body = buffer.WrittenMemory;
            if (body.Span.StartsWith(Utf8Bom))
            {
                body = body[Utf8Bom.Length..];
            }
            try
            {
                return onSuccess(body, message);
            }
            catch (JsonException ex)
            {
                return TOutcome.FromFailure(new UnexpectedResponse((int)message.StatusCode, ApiErrorCodes.InvalidJson, ex.Message, RequestIdOf(message)));
            }
        }
    }

    private async Task<(TOutcome Outcome, bool HandedOff)> OpenStreamAsync<TOutcome>(
        HttpResponseMessage response,
        SdkCall call,
        SdkDeadline deadline,
        string accept,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        bool allowNotModified,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (allowNotModified && response.StatusCode == HttpStatusCode.NotModified)
        {
            return (HandOff(response, Stream.Null, onSuccess), false);
        }
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                return (TOutcome.FromFailure(await ReadFailureAsync(response, call, deadline, cancellationToken).ConfigureAwait(false)), false);
            }
        }

        Stream content;
        try
        {
            content = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            response.Dispose();
            return (TOutcome.FromFailure(new RequestTimedOut($"Opening the response stream {deadline.Describe()}.", !call.Idempotent)), false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            response.Dispose();
            return (TOutcome.FromFailure(new TransportFailure(ex.Message, !call.Idempotent)), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            response.Dispose();
            return (TOutcome.FromFailure(new TransportFailure($"The response stream failed: {ex.GetType().Name}: {ex.Message}", !call.Idempotent) { Code = ApiErrorCodes.CallbackPanicked }), false);
        }

        if (string.Equals(accept, CollectionClient.EventStreamMediaType, StringComparison.Ordinal))
        {
            return (HandOff(response, content, onSuccess), false);
        }
        var tracked = new ProgressStream(content, deadline, ownsDeadline: true);
        return (HandOff(response, tracked, onSuccess), true);
    }

    private static TOutcome HandOff<TOutcome>(
        HttpResponseMessage response,
        Stream stream,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        try
        {
            return onSuccess(response, stream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<TOutcome> ReadHeadAsync<TOutcome>(
        SdkResponse response,
        SdkCall call,
        SdkDeadline deadline,
        Func<HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using (response)
        {
            var message = response.Message;
            return message.IsSuccessStatusCode || message.StatusCode == HttpStatusCode.NotModified
                ? onSuccess(message)
                : TOutcome.FromFailure(await ReadFailureAsync(message, call, deadline, cancellationToken).ConfigureAwait(false));
        }
    }
}
