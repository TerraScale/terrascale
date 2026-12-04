using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public readonly record struct ServerFailure(int StatusCode, string Code, string Message);

public readonly record struct TransportFailure(string Message);

public readonly record struct RequestTimedOut(string Message);

public readonly record struct UnexpectedResponse(int StatusCode, string Code, string Message);

internal readonly record struct SdkErrorReply(int StatusCode, string Code, string Message)
{
    public UnexpectedResponse Unexpected() => new(StatusCode, Code, Message);
}

internal sealed record SdkErrorBody(string? Code, string? Message, string? Title, string? Detail);

internal interface ISdkOutcome<TSelf>
    where TSelf : ISdkOutcome<TSelf>
{
    static abstract TSelf FromError(SdkErrorReply error);

    static abstract TSelf FromServerFailure(ServerFailure failure);

    static abstract TSelf FromTransportFailure(TransportFailure failure);

    static abstract TSelf FromTimeout(RequestTimedOut timeout);

    static abstract TSelf FromUnexpected(UnexpectedResponse response);
}

internal readonly union HttpExchangeOutcome(HttpResponseMessage, TransportFailure, RequestTimedOut);

internal static class SdkPath
{
    public static string Segment(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        return Uri.EscapeDataString(value);
    }

    public static string Key(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
    }

    public static string List(IEnumerable<string> values) => string.Join(',', values.Select(Uri.EscapeDataString));
}

internal sealed class SdkHttpLease(HttpClient httpClient, bool ownsHttpClient) : IDisposable
{
    private int _references = 1;

    public HttpClient HttpClient { get; } = httpClient;

    public SdkHttpLease Acquire()
    {
        var current = Volatile.Read(ref _references);
        while (true)
        {
            ObjectDisposedException.ThrowIf(current == 0, this);
            var observed = Interlocked.CompareExchange(ref _references, current + 1, current);
            if (observed == current)
            {
                return this;
            }
            current = observed;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0 && ownsHttpClient)
        {
            HttpClient.Dispose();
        }
    }
}

internal sealed class SdkTransport(HttpClient httpClient, Uri baseAddress, string? token)
{
    private const string JsonMediaType = "application/json";

    private string? _token = token;

    public string? Token
    {
        get => Volatile.Read(ref _token);
        set => Volatile.Write(ref _token, value);
    }

    public SdkTransport WithToken(string? token) => new(httpClient, baseAddress, token);

    public static ByteArrayContent Json<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));
        content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType);
        return content;
    }

    public async Task<TOutcome> SendJsonAsync<TBody, TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using var request = CreateRequest(method, path, content);
        var exchange = await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await ReadJsonAsync(response, responseType, onSuccess, cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromTransportFailure(failure),
            RequestTimedOut timeout => TOutcome.FromTimeout(timeout),
        };
    }

    public async Task<TOutcome> SendDownloadAsync<TOutcome>(
        string path,
        string key,
        Func<DownloadedObject, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using var request = CreateRequest(HttpMethod.Get, path, null);
        var exchange = await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            HttpResponseMessage response => await OpenDownloadAsync(response, key, onSuccess, cancellationToken).ConfigureAwait(false),
            TransportFailure failure => TOutcome.FromTransportFailure(failure),
            RequestTimedOut timeout => TOutcome.FromTimeout(timeout),
        };
    }

    public static TOutcome ReadTypedDocument<T, TOutcome>(
        StoredDocument document,
        JsonTypeInfo<T> typeInfo,
        Func<TypedDocument<T>, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        TypedDocument<T>? typed;
        try
        {
            typed = ToTyped(document, typeInfo);
        }
        catch (JsonException ex)
        {
            return TOutcome.FromUnexpected(InvalidDocument(document, ex.Message));
        }
        return typed is { } value
            ? onSuccess(value)
            : TOutcome.FromUnexpected(InvalidDocument(document, "Document data deserialized to null."));
    }

    public static TOutcome ReadTypedQuery<T, TOutcome>(
        QueryResponse response,
        JsonTypeInfo<T> typeInfo,
        Func<TypedQueryPage<T>, TOutcome> onSuccess)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        var items = new List<TypedDocument<T>>(response.Items.Count);
        foreach (var document in response.Items)
        {
            TypedDocument<T>? typed;
            try
            {
                typed = ToTyped(document, typeInfo);
            }
            catch (JsonException ex)
            {
                return TOutcome.FromUnexpected(InvalidDocument(document, ex.Message));
            }
            if (typed is not { } value)
            {
                return TOutcome.FromUnexpected(InvalidDocument(document, "Document data deserialized to null."));
            }
            items.Add(value);
        }
        return onSuccess(new TypedQueryPage<T>(items, response.Total, response.Limit, response.Offset));
    }

    private static TypedDocument<T>? ToTyped<T>(StoredDocument document, JsonTypeInfo<T> typeInfo)
    {
        var element = JsonSerializer.SerializeToElement(document.Data, SdkJsonContext.Default.IReadOnlyDictionaryStringJsonElement);
        return element.Deserialize(typeInfo) is { } value
            ? new TypedDocument<T>(document.Id, document.CreatedAt, document.UpdatedAt, value, document.Data)
            : null;
    }

    private static UnexpectedResponse InvalidDocument(StoredDocument document, string detail) =>
        new(200, "invalid_document", $"Document '{document.Id}' does not match the requested type: {detail}");

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, new Uri(baseAddress, path)) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        if (Token is { Length: > 0 } bearer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        return request;
    }

    private async Task<HttpExchangeOutcome> ExchangeAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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

    private static async Task<TOutcome> ReadJsonAsync<TBody, TOutcome>(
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
                return await ReadFailureAsync<TOutcome>(response, cancellationToken).ConfigureAwait(false);
            }

            var status = (int)response.StatusCode;
            TBody? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync(responseType, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return TOutcome.FromTimeout(new RequestTimedOut($"Reading the response body timed out (HTTP {status})."));
            }
            catch (HttpRequestException ex)
            {
                return TOutcome.FromTransportFailure(new TransportFailure(ex.Message));
            }
            catch (IOException ex)
            {
                return TOutcome.FromTransportFailure(new TransportFailure(ex.Message));
            }
            catch (JsonException ex)
            {
                return TOutcome.FromUnexpected(new UnexpectedResponse(status, "invalid_json", ex.Message));
            }

            return body is { } value
                ? onSuccess(value)
                : TOutcome.FromUnexpected(new UnexpectedResponse(status, "empty_response", "The response body was null."));
        }
    }

    private static async Task<TOutcome> OpenDownloadAsync<TOutcome>(
        HttpResponseMessage response,
        string key,
        Func<DownloadedObject, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                return await ReadFailureAsync<TOutcome>(response, cancellationToken).ConfigureAwait(false);
            }
        }

        Stream content;
        try
        {
            content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            response.Dispose();
            return TOutcome.FromTimeout(new RequestTimedOut($"Opening the download stream for '{key}' timed out."));
        }
        catch (HttpRequestException ex)
        {
            response.Dispose();
            return TOutcome.FromTransportFailure(new TransportFailure(ex.Message));
        }
        catch (IOException ex)
        {
            response.Dispose();
            return TOutcome.FromTransportFailure(new TransportFailure(ex.Message));
        }

        var headers = response.Content.Headers;
        return onSuccess(new DownloadedObject(response, content, key, headers.ContentType?.ToString(), headers.ContentLength));
    }

    private static async Task<TOutcome> ReadFailureAsync<TOutcome>(HttpResponseMessage response, CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        var status = (int)response.StatusCode;
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TOutcome.FromTimeout(new RequestTimedOut($"Reading the error body timed out (HTTP {status})."));
        }
        catch (HttpRequestException ex)
        {
            return TOutcome.FromTransportFailure(new TransportFailure(ex.Message));
        }
        catch (IOException ex)
        {
            return TOutcome.FromTransportFailure(new TransportFailure(ex.Message));
        }

        var body = ParseErrorBody(text);
        var code = body?.Code is { Length: > 0 } explicitCode ? explicitCode : FallbackCode(status);
        var message = FirstText(body?.Message, body?.Detail, body?.Title, response.ReasonPhrase, text) is { } found
            ? found
            : string.Create(CultureInfo.InvariantCulture, $"HTTP {status}");
        return status >= 500
            ? TOutcome.FromServerFailure(new ServerFailure(status, code, message))
            : TOutcome.FromError(new SdkErrorReply(status, code, message));
    }

    private static SdkErrorBody? ParseErrorBody(string text)
    {
        if (text.Length == 0 || text[0] != '{')
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(text, SdkJsonContext.Default.SdkErrorBody);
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

    private static string FallbackCode(int status) => status switch
    {
        400 => "validation_error",
        401 => "unauthorized",
        403 => "forbidden",
        409 => "conflict",
        >= 500 => "server_error",
        _ => string.Create(CultureInfo.InvariantCulture, $"http_{status}"),
    };
}
