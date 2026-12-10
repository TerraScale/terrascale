using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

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

internal readonly union HttpExchangeOutcome(SdkResponse, TransportFailure, RequestTimedOut);

internal sealed partial class SdkTransport
{
    private const int MaxPlainErrorLength = 512;

    private const int MaxErrorBodyBytes = 64 * 1024;

    private const int MaxPresizedBody = 4 * 1024 * 1024;

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(2);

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
        var body = content is not null && call.Duration == SdkDuration.Long ? new ProgressContent(content, deadline) : content;
        var completion = method == HttpMethod.Head ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;
        var attempts = call.Replayable ? policy.MaxAttempts : 1;
        var authorized = HasHeader(headers, "Authorization") || HasHeader(session.Headers, "Authorization");
        var hasBookmark = (session.ForwardBookmarks && session.Bookmarks.Current is not null)
            || HasHeader(headers, CausalBookmark.HeaderName)
            || HasHeader(session.Headers, CausalBookmark.HeaderName);
        var readProjectKey = !authorized && !hasBookmark && !session.ExclusiveToken
            ? EdgeReadTokenCache.EligibleReadProjectKey(method, path)
            : null;
        var inferredProject = EdgeReadTokenCache.IsInferredProjectPath(path);
        var dbKey = regionHints is not null ? RegionHintCache.DatabaseRouteKey(path) : null;
        var reauthorized = false;
        var edgeTokenFailed = false;
        var pinFallback = false;
        string? renewed = null;
        for (var attempt = 1; ; attempt++)
        {
            var pinnedOrigin = !pinFallback && dbKey is not null && regionHints is not null
                ? regionHints.TryGet(dbKey, timeProvider)
                : null;
            var origin = pinnedOrigin ?? baseAddress;
            string? usedEdgeToken = null;
            SdkBearerOutcome resolved;
            if (!edgeTokenFailed && renewed is null && readProjectKey is not null
                && session.ReadTokens.TryGet(readProjectKey, timeProvider) is { } cachedReadToken)
            {
                usedEdgeToken = cachedReadToken;
                resolved = new SdkBearer(cachedReadToken, Provided: false);
            }
            else
            {
                resolved = renewed is { } fresh ? (SdkBearerOutcome)new SdkBearer(fresh, Provided: true) : await BearerAsync(authorized, cancellationToken).ConfigureAwait(false);
            }
            var (bearer, unavailable) = Split(resolved);
            if (unavailable is { } failure)
            {
                return failure;
            }
            var request = CreateRequest(method, origin, path, body, accept, headers, bearer.Token);
            var target = $"{method} {request.RequestUri}";
            HttpResponseMessage? response = null;
            try
            {
                deadline.Touch();
                response = await httpClient.SendAsync(request, completion, deadline.Token).ConfigureAwait(false);
                ObserveBookmarks(response);
                ObserveAffinity(method, response);
                if (dbKey is not null && regionHints is not null)
                {
                    ObserveRegionHint(dbKey, response);
                }
                if (response.IsSuccessStatusCode && !authorized && !session.ExclusiveToken)
                {
                    ObserveReadToken(response, inferredProject);
                }
                deadline.Touch();
                if (pinnedOrigin is not null && dbKey is not null && regionHints is not null && (int)response.StatusCode >= 500)
                {
                    regionHints.Evict(dbKey, pinnedOrigin);
                    if (call.Replayable && !pinFallback)
                    {
                        pinFallback = true;
                        response.Dispose();
                        attempt--;
                        continue;
                    }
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
                if (attempt < attempts && RetryDelay(response, call, attempt) is { } wait && deadline.Allows(wait) && !await IsQueryTimeoutAsync(response, deadline).ConfigureAwait(false))
                {
                    response.Dispose();
                    await Task.Delay(wait, timeProvider, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var buffer = buffered && response.IsSuccessStatusCode ? await BufferAsync(response, deadline).ConfigureAwait(false) : null;
                return new SdkResponse(response, buffer);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                response?.Dispose();
                if (TryEvictPinnedFallback(dbKey, pinnedOrigin, call.Replayable, ref pinFallback))
                {
                    if (deadline.TryRearm())
                    {
                        attempt--;
                        continue;
                    }
                }
                var message = deadline.TimedOut
                    ? $"{target} {deadline.Describe()}."
                    : string.Create(CultureInfo.InvariantCulture, $"{target} exceeded HttpClient.Timeout ({httpClient.Timeout.TotalSeconds:0.###}s).");
                if (call.Idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return new RequestTimedOut(message, !call.Idempotent);
            }
            catch (HttpRequestException ex) when (NeverSent(ex) && response is null)
            {
                if (TryEvictPinnedFallback(dbKey, pinnedOrigin, call.Replayable, ref pinFallback))
                {
                    if (deadline.TryRearm())
                    {
                        attempt--;
                        continue;
                    }
                }
                if (attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return new TransportFailure($"{target} could not connect: {ex.Message}");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                response?.Dispose();
                if (TryEvictPinnedFallback(dbKey, pinnedOrigin, call.Replayable, ref pinFallback))
                {
                    if (deadline.TryRearm())
                    {
                        attempt--;
                        continue;
                    }
                }
                if (call.Idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return new TransportFailure($"{target} failed: {ex.Message}", !call.Idempotent);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                response?.Dispose();
                if (call.Idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                return new TransportFailure($"{target} failed inside the HTTP handler: {ex.GetType().Name}: {ex.Message}", !call.Idempotent) { Code = ApiErrorCodes.CallbackPanicked };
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
                TransportFailure failure => (TOutcome.FromFailure(failure), false),
                RequestTimedOut timeout => (TOutcome.FromFailure(timeout), false),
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
        string? token)
    {
        var request = new HttpRequestMessage(method, new Uri(origin, path)) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        if (token is { Length: > 0 } bearer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (session.ForwardBookmarks && session.Bookmarks.Current is { } bookmark)
        {
            request.Headers.TryAddWithoutValidation(CausalBookmark.HeaderName, bookmark);
        }
        if (session.Affinity.Current(timeProvider) is { } affinity)
        {
            request.Headers.TryAddWithoutValidation(EdgeHeaders.Affinity, affinity);
        }
        ApplyHeaders(request, session.Headers);
        ApplyHeaders(request, headers);
        return request;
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
        foreach (var (name, value) in headers)
        {
            if (string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase) && value.Length > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        foreach (var (name, value) in headers)
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private void ObserveBookmarks(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues(CausalBookmark.HeaderName, out var values))
        {
            foreach (var value in values)
            {
                session.Bookmarks.Observe(value);
            }
        }
    }

    private void ObserveAffinity(HttpMethod method, HttpResponseMessage response)
    {
        if (Unsafe(method) && response.Headers.TryGetValues(EdgeHeaders.Affinity, out var values))
        {
            foreach (var value in values)
            {
                session.Affinity.Observe(value);
            }
        }
    }

    private void ObserveReadToken(HttpResponseMessage response, bool inferredProject)
    {
        if (response.Headers.TryGetValues(EdgeHeaders.ReadToken, out var values))
        {
            foreach (var value in values)
            {
                session.ReadTokens.Observe(value, inferredProject, timeProvider);
            }
        }
    }

    private void ObserveRegionHint(string dbKey, HttpResponseMessage response)
    {
        if (regionHints is not null && response.Headers.TryGetValues(EdgeHeaders.Regions, out var values))
        {
            foreach (var value in values)
            {
                regionHints.Observe(dbKey, value, timeProvider);
            }
        }
    }

    private bool TryEvictPinnedFallback(string? dbKey, Uri? pinnedOrigin, bool replayable, ref bool pinFallback)
    {
        if (pinnedOrigin is null || dbKey is null || regionHints is null)
        {
            return false;
        }

        regionHints.Evict(dbKey, pinnedOrigin);
        if (!replayable || pinFallback)
        {
            return false;
        }

        pinFallback = true;
        return true;
    }

    private static bool Unsafe(HttpMethod method) =>
        method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Patch || method == HttpMethod.Delete;

    private static bool NeverSent(HttpRequestException exception) => exception.HttpRequestError
        is HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError
        or HttpRequestError.SecureConnectionError
        or HttpRequestError.ProxyTunnelError;

    private TimeSpan? RetryDelay(HttpResponseMessage response, SdkCall call, int attempt)
    {
        var status = (int)response.StatusCode;
        if (status != 429 && !(call.Idempotent && status is 502 or 503 or 504))
        {
            return null;
        }
        if (RetryAfter(response) is { } after)
        {
            return after <= MaxRetryAfter ? after : null;
        }
        return Jitter(attempt);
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
            : TOutcome.FromFailure(new UnexpectedResponse(
                (int)response.StatusCode,
                ApiErrorCodes.EmptyResponse,
                "The response body was null.",
                RequestIdOf(response)));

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

    private async Task<ApiFailure> ReadFailureAsync(HttpResponseMessage response, SdkCall call, SdkDeadline deadline, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var text = await ReadErrorTextAsync(response, deadline, cancellationToken).ConfigureAwait(false);
        var body = ParseErrorBody(text);
        var code = FirstText(body?.Code, body?.OAuthCode, body?.NestedCode) is { Length: > 0 } explicitCode ? explicitCode : ApiFailureExtensions.FallbackCode(status);
        var message = FirstText(body?.Message, body?.NestedMessage, body?.ErrorDescription, body?.Detail, body?.Title, response.ReasonPhrase, PlainText(text)) is { } found
            ? found
            : string.Create(CultureInfo.InvariantCulture, $"HTTP {status}");
        var requestId = FirstText(body?.RequestId, RequestIdOf(response));
        var retryAfter = RetryAfter(response) is { } after ? (int?)Math.Ceiling(after.TotalSeconds) : null;
        return ApiFailureExtensions.FromStatus(status, code, message, requestId, retryAfter, call.Idempotent, RegionOf(response), FailoverOf(response));
    }

    private static string? RegionOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues(EdgeHeaders.Region, out var values)
        && values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) is { } region
            ? region.Trim()
            : null;

    private static List<string>? FailoverOf(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(EdgeHeaders.Failover, out var values))
        {
            return null;
        }
        var regions = new List<string>();
        foreach (var value in values)
        {
            foreach (var region in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                regions.Add(region);
            }
        }
        return regions.Count > 0 ? regions : null;
    }

    private static async Task<bool> IsQueryTimeoutAsync(HttpResponseMessage response, SdkDeadline deadline)
    {
        if (response.StatusCode != HttpStatusCode.GatewayTimeout)
        {
            return false;
        }
        await response.Content.LoadIntoBufferAsync(deadline.Token).ConfigureAwait(false);
        var buffered = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
        var body = ParseErrorBody(Encoding.UTF8.GetString(buffered, 0, Math.Min(buffered.Length, MaxErrorBodyBytes)));
        return string.Equals(body?.Code, ApiErrorCodes.QueryTimeout, StringComparison.Ordinal);
    }

    private static async Task<string> ReadErrorTextAsync(HttpResponseMessage response, SdkDeadline deadline, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxErrorBodyBytes];
        var total = 0;
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total), deadline.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    total += read;
                    deadline.Touch();
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
        }
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    private static SdkErrorBody? ParseErrorBody(string text)
    {
        if (text.Length == 0 || text[0] != '{')
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(text, SdkWireJsonContext.Default.SdkErrorBody);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? PlainText(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '<')
        {
            return null;
        }
        return trimmed.Length > MaxPlainErrorLength ? trimmed[..MaxPlainErrorLength] : trimmed;
    }

    private static string? FirstText(params ReadOnlySpan<string?> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }
        return null;
    }
}
