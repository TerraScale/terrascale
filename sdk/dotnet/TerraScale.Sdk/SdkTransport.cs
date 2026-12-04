using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

internal sealed record SdkErrorBody(string? Code, string? Message, string? Title, string? Detail, string? RequestId);

internal readonly union HttpExchangeOutcome(HttpResponseMessage, TransportFailure, RequestTimedOut);

internal sealed class SdkTransport(HttpClient httpClient, Uri baseAddress, SdkSession session, TimeProvider timeProvider)
{
    public const string JsonMediaType = "application/json";

    public const string RequestIdHeader = "X-Request-ID";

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
        using var request = CreateRequest(method, path, content, JsonMediaType, headers);
        var exchange = await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await ReadJsonAsync(response, responseType, onSuccess, cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromFailure(failure),
            RequestTimedOut timeout => TOutcome.FromFailure(timeout),
        };
    }

    public async Task<TOutcome> SendStreamAsync<TOutcome>(
        HttpMethod method,
        string path,
        string accept,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using var request = CreateRequest(method, path, null, accept, headers);
        var exchange = await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await OpenStreamAsync(response, onSuccess, cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromFailure(failure),
            RequestTimedOut timeout => TOutcome.FromFailure(timeout),
        };
    }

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

    private async Task<HttpExchangeOutcome> ExchangeAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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
    }

    private async Task<TOutcome> ReadJsonAsync<TBody, TOutcome>(
        HttpResponseMessage response,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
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
                ? onSuccess(value)
                : TOutcome.FromFailure(new UnexpectedResponse(status, ApiErrorCodes.EmptyResponse, "The response body was null.", RequestIdOf(response)));
        }
    }

    private async Task<TOutcome> OpenStreamAsync<TOutcome>(
        HttpResponseMessage response,
        Func<HttpResponseMessage, Stream, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                return TOutcome.FromFailure(await ReadFailureAsync(response, cancellationToken).ConfigureAwait(false));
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

    private async Task<ApiFailure> ReadFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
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
        var code = body?.Code is { Length: > 0 } explicitCode ? explicitCode : ApiFailureExtensions.FallbackCode(status);
        var message = FirstText(body?.Message, body?.Detail, body?.Title, response.ReasonPhrase, text) is { } found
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
