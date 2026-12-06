using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

internal sealed record SdkErrorBody(
    string? Code,
    string? Message,
    string? Title,
    string? Detail,
    string? RequestId,
    [property: JsonPropertyName("error")] JsonElement? Error = null,
    [property: JsonPropertyName("error_description")] string? ErrorDescription = null)
{
    public string? OAuthCode => Error is { ValueKind: JsonValueKind.String } code ? code.GetString() : null;
}

internal readonly union HttpExchangeOutcome(HttpResponseMessage, TransportFailure, RequestTimedOut);

internal sealed class SdkTransport(HttpClient httpClient, Uri baseAddress, SdkSession session, TimeProvider timeProvider)
{
    public const string JsonMediaType = "application/json";

    public const string RequestIdHeader = "X-Request-ID";

    private const int MaxPlainErrorLength = 512;

    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoHeaders = [];

    public SdkSession Session => session;

    public TimeProvider TimeProvider => timeProvider;

    public Uri BaseAddress => baseAddress;

    public SdkTransport WithSession(SdkSession next) => new(httpClient, baseAddress, next, timeProvider);

    public static ByteArrayContent Json<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));
        content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType);
        return content;
    }

    public Task<TOutcome> GetAsync<TBody, TOutcome>(string path, Func<TBody, TOutcome> onSuccess, CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(HttpMethod.Get, path, null, NoHeaders, SdkJson.TypeInfo<TBody>(), onSuccess, cancellationToken);

    public Task<TOutcome> DeleteAsync<TBody, TOutcome>(string path, Func<TBody, TOutcome> onSuccess, CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(HttpMethod.Delete, path, null, NoHeaders, SdkJson.TypeInfo<TBody>(), onSuccess, cancellationToken);

    public Task<TOutcome> PostEmptyAsync<TBody, TOutcome>(string path, Func<TBody, TOutcome> onSuccess, CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(HttpMethod.Post, path, null, NoHeaders, SdkJson.TypeInfo<TBody>(), onSuccess, cancellationToken);

    public Task<TOutcome> SendBodyAsync<TRequest, TBody, TOutcome>(
        HttpMethod method,
        string path,
        TRequest request,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(method, path, Json(request, SdkJson.TypeInfo<TRequest>()), NoHeaders, SdkJson.TypeInfo<TBody>(), onSuccess, cancellationToken);

    public Task<TOutcome> SendJsonAsync<TBody, TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(method, path, content, NoHeaders, responseType, onSuccess, cancellationToken);

    public async Task<TOutcome> SendJsonAsync<TBody, TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (SdkPath.Validate(path) is { } invalid)
        {
            content?.Dispose();
            return TOutcome.FromFailure(invalid);
        }
        using var request = CreateRequest(method, path, content, JsonMediaType, headers);
        var exchange = await ExchangeAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await ReadJsonAsync(response, responseType, (body, _) => onSuccess(body), cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromFailure(failure),
            RequestTimedOut timeout => TOutcome.FromFailure(timeout),
        };
    }

    public async Task<TOutcome> SendTrackedJsonAsync<TBody, TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, string?, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (SdkPath.Validate(path) is { } invalid)
        {
            content?.Dispose();
            return TOutcome.FromFailure(invalid);
        }
        using var request = CreateRequest(method, path, content, JsonMediaType, NoHeaders);
        var exchange = await ExchangeAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await ReadJsonAsync(
                response,
                responseType,
                (body, message) => onSuccess(body, BookmarkOf(message)),
                cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromFailure(failure),
            RequestTimedOut timeout => TOutcome.FromFailure(timeout),
        };
    }

    public async Task<TOutcome> PostStreamAsync<TOutcome>(
        string path,
        HttpContent content,
        string accept,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (SdkPath.Validate(path) is { } invalid)
        {
            content.Dispose();
            return TOutcome.FromFailure(invalid);
        }
        using var request = CreateRequest(HttpMethod.Post, path, content, accept, NoHeaders);
        var exchange = await ExchangeAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await OpenStreamAsync(response, onSuccess, allowNotModified: false, cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromFailure(failure),
            RequestTimedOut timeout => TOutcome.FromFailure(timeout),
        };
    }

    public Task<TOutcome> SendStreamAsync<TOutcome>(
        HttpMethod method,
        string path,
        string accept,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendStreamAsync(method, path, accept, headers, onSuccess, allowNotModified: false, cancellationToken);

    public async Task<TOutcome> SendStreamAsync<TOutcome>(
        HttpMethod method,
        string path,
        string accept,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        bool allowNotModified,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (SdkPath.Validate(path) is { } invalid)
        {
            return TOutcome.FromFailure(invalid);
        }
        using var request = CreateRequest(method, path, null, accept, headers);
        var exchange = await ExchangeAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await OpenStreamAsync(response, onSuccess, allowNotModified, cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromFailure(failure),
            RequestTimedOut timeout => TOutcome.FromFailure(timeout),
        };
    }

    public async Task<TOutcome> SendHeadAsync<TOutcome>(
        string path,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        Func<HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (SdkPath.Validate(path) is { } invalid)
        {
            return TOutcome.FromFailure(invalid);
        }
        using var request = CreateRequest(HttpMethod.Head, path, null, "*/*", headers);
        var exchange = await ExchangeAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await ReadHeadAsync(response, onSuccess, cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromFailure(failure),
            RequestTimedOut timeout => TOutcome.FromFailure(timeout),
        };
    }

    public Uri ResolveUri(string path) => new(baseAddress, path);

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        HttpContent? content,
        string accept,
        IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        var request = new HttpRequestMessage(method, new Uri(baseAddress, path)) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        if (session.Token is { Length: > 0 } bearer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (session.ForwardBookmarks && session.Bookmarks.Current is { } bookmark)
        {
            request.Headers.TryAddWithoutValidation(CausalBookmark.HeaderName, bookmark);
        }
        ApplyHeaders(request, session.Headers);
        ApplyHeaders(request, headers);
        return request;
    }

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        foreach (var (name, value) in headers)
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private async Task<HttpExchangeOutcome> ExchangeAsync(
        HttpRequestMessage request,
        HttpCompletionOption completion,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await httpClient.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            if (response.Headers.TryGetValues(CausalBookmark.HeaderName, out var values))
            {
                foreach (var value in values)
                {
                    session.Bookmarks.Observe(value);
                }
            }
            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RequestTimedOut($"{request.Method} {request.RequestUri} timed out after {httpClient.Timeout}.");
        }
        catch (HttpRequestException ex)
        {
            return new TransportFailure($"{request.Method} {request.RequestUri} failed: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new TransportFailure($"{request.Method} {request.RequestUri} failed: {ex.Message}");
        }
    }

    private async Task<TOutcome> ReadJsonAsync<TBody, TOutcome>(
        HttpResponseMessage response,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return TOutcome.FromFailure(await ReadFailureAsync(response, cancellationToken).ConfigureAwait(false));
            }

            var status = (int)response.StatusCode;
            TBody? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync(responseType, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return TOutcome.FromFailure(new RequestTimedOut($"Reading the response body timed out (HTTP {status})."));
            }
            catch (HttpRequestException ex)
            {
                return TOutcome.FromFailure(new TransportFailure(ex.Message));
            }
            catch (IOException ex)
            {
                return TOutcome.FromFailure(new TransportFailure(ex.Message));
            }
            catch (JsonException ex)
            {
                return TOutcome.FromFailure(new UnexpectedResponse(status, ApiErrorCodes.InvalidJson, ex.Message, RequestIdOf(response)));
            }

            return body is { } value
                ? onSuccess(value, response)
                : TOutcome.FromFailure(new UnexpectedResponse(status, ApiErrorCodes.EmptyResponse, "The response body was null.", RequestIdOf(response)));
        }
    }

    private async Task<TOutcome> OpenStreamAsync<TOutcome>(
        HttpResponseMessage response,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        bool allowNotModified,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (allowNotModified && response.StatusCode == HttpStatusCode.NotModified)
        {
            return onSuccess(response, Stream.Null);
        }
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                using var bodyTimeout = BodyTimeout(cancellationToken);
                return TOutcome.FromFailure(await ReadFailureAsync(response, cancellationToken, bodyTimeout.Token).ConfigureAwait(false));
            }
        }

        try
        {
            var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return onSuccess(response, content);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            response.Dispose();
            return TOutcome.FromFailure(new RequestTimedOut("Opening the response stream timed out."));
        }
        catch (HttpRequestException ex)
        {
            response.Dispose();
            return TOutcome.FromFailure(new TransportFailure(ex.Message));
        }
        catch (IOException ex)
        {
            response.Dispose();
            return TOutcome.FromFailure(new TransportFailure(ex.Message));
        }
    }

    private async Task<TOutcome> ReadHeadAsync<TOutcome>(
        HttpResponseMessage response,
        Func<HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using (response)
        {
            return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified
                ? onSuccess(response)
                : TOutcome.FromFailure(await ReadFailureAsync(response, cancellationToken).ConfigureAwait(false));
        }
    }

    private LinkedTimeout BodyTimeout(CancellationToken cancellationToken)
    {
        var timeout = httpClient.Timeout;
        var timer = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(timeout, timeProvider)
            : new CancellationTokenSource();
        return new LinkedTimeout(timer, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token));
    }

    private Task<ApiFailure> ReadFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        ReadFailureAsync(response, cancellationToken, cancellationToken);

    private async Task<ApiFailure> ReadFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken, CancellationToken readToken)
    {
        var status = (int)response.StatusCode;
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(readToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RequestTimedOut($"Reading the error body timed out (HTTP {status}).");
        }
        catch (HttpRequestException ex)
        {
            return new TransportFailure(ex.Message);
        }
        catch (IOException ex)
        {
            return new TransportFailure(ex.Message);
        }

        var body = ParseErrorBody(text);
        var code = FirstText(body?.Code, body?.OAuthCode) is { Length: > 0 } explicitCode ? explicitCode : ApiFailureExtensions.FallbackCode(status);
        var message = FirstText(body?.Message, body?.ErrorDescription, body?.Detail, body?.Title, response.ReasonPhrase, PlainText(text)) is { } found
            ? found
            : string.Create(CultureInfo.InvariantCulture, $"HTTP {status}");
        var requestId = FirstText(body?.RequestId, RequestIdOf(response));
        return ApiFailureExtensions.FromStatus(status, code, message, requestId, RetryAfterSeconds(response));
    }

    private int? RetryAfterSeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } retry)
        {
            return null;
        }
        if (retry.Delta is { } delta)
        {
            return (int)Math.Max(0, Math.Ceiling(delta.TotalSeconds));
        }
        if (retry.Date is { } date)
        {
            return (int)Math.Max(0, Math.Ceiling((date - timeProvider.GetUtcNow()).TotalSeconds));
        }
        return null;
    }

    internal static string? BookmarkOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues(CausalBookmark.HeaderName, out var values) ? values.FirstOrDefault() : null;

    internal static string? RequestIdOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues(RequestIdHeader, out var values) ? values.FirstOrDefault() : null;

    private static SdkErrorBody? ParseErrorBody(string text)
    {
        if (text.Length == 0 || text[0] != '{')
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(text, SdkJson.TypeInfo<SdkErrorBody>());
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

internal readonly struct LinkedTimeout(CancellationTokenSource timer, CancellationTokenSource linked) : IDisposable
{
    public CancellationToken Token => linked.Token;

    public void Dispose()
    {
        linked.Dispose();
        timer.Dispose();
    }
}
