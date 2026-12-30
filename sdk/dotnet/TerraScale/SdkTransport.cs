using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

internal sealed record SdkErrorBody(
    string? Code,
    string? Message,
    string? Title,
    string? Detail,
    string? RequestId,
    [property: JsonPropertyName("error")] JsonElement? Error = null,
    [property: JsonPropertyName("error_description")] string? ErrorDescription = null,
    IReadOnlyList<string>? Databases = null,
    JsonElement? Operation = null)
{
    public string? OAuthCode => Error is { ValueKind: JsonValueKind.String } code ? code.GetString() : null;

    public string? NestedCode => NestedText("code");

    public string? NestedMessage => NestedText("message");

    public ApiErrorOperation? FailedOperation =>
        Operation is { ValueKind: JsonValueKind.Object } operation
            && operation.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var position)
            ? new ApiErrorOperation(position, TextOf(operation, "collection"), TextOf(operation, "id"))
            : null;

    private static string? TextOf(JsonElement source, string name) =>
        source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private string? NestedText(string name) =>
        Error is { ValueKind: JsonValueKind.Object } error ? TextOf(error, name) : null;
}

internal sealed partial class SdkTransport(
    HttpClient httpClient,
    Uri baseAddress,
    SdkSession session,
    TimeProvider timeProvider,
    SdkPolicy policy,
    JsonSerializerOptions? userJsonOptions = null,
    Uri? filesBaseAddress = null,
    RegionHintCache? regionHints = null,
    QueueBatcherPool? queueBatchers = null,
    bool autoBatch = true)
{
    public const string JsonMediaType = "application/json";

    public const string RequestIdHeader = "X-Request-ID";

    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoHeaders = [];

    private readonly Uri _filesBaseAddress = filesBaseAddress ?? baseAddress;

    public SdkSession Session => session;

    public TimeProvider TimeProvider => timeProvider;

    public Uri BaseAddress => baseAddress;

    public Uri FilesBaseAddress => _filesBaseAddress;

    public JsonSerializerOptions? UserJsonOptions => userJsonOptions;

    public SdkPolicy Policy => policy;

    public QueueBatcherPool? QueueBatchers => queueBatchers;

    public bool AutoBatch => autoBatch;

    public SdkTransport WithSession(SdkSession next) => new(httpClient, baseAddress, next, timeProvider, policy, userJsonOptions, _filesBaseAddress, regionHints, queueBatchers, autoBatch);

    public SdkTransport WithPolicy(SdkPolicy next) => new(httpClient, baseAddress, session, timeProvider, next, userJsonOptions, _filesBaseAddress, regionHints, queueBatchers, autoBatch);

    public SdkTransport ForFiles() => ReferenceEquals(_filesBaseAddress, baseAddress) && regionHints is null
        ? this
        : new(httpClient, _filesBaseAddress, session, timeProvider, policy, userJsonOptions, _filesBaseAddress, regionHints: null, queueBatchers, autoBatch);

    public static HttpContent Json<T>(T value, JsonTypeInfo<T> typeInfo) => Json(value, typeInfo, null);

    public static HttpContent Json<T>(T value, JsonTypeInfo<T> typeInfo, ITerraScaleDocumentCodec<T>? codec)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var buffer = new PooledBufferWriter();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions(typeInfo.Options)))
            {
                if (codec is not null)
                {
                    codec.Write(writer, value);
                }
                else
                {
                    JsonSerializer.Serialize(writer, value, typeInfo);
                }
            }
            return new PooledJsonContent(buffer);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public static HttpContent WriteJson(Action<Utf8JsonWriter> write) => WriteJson(SdkJson.Options, write);

    public static HttpContent WriteJson(JsonSerializerOptions options, Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(write);
        var buffer = new PooledBufferWriter();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions(options)))
            {
                write(writer);
            }
            return new PooledJsonContent(buffer);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public Task<TOutcome> GetAsync<TBody, TOutcome>(
        string path,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(HttpMethod.Get, path, null, NoHeaders, responseType, onSuccess, cancellationToken);

    public Task<TOutcome> DeleteAsync<TBody, TOutcome>(
        string path,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(HttpMethod.Delete, path, null, NoHeaders, responseType, onSuccess, cancellationToken);

    public Task<TOutcome> PostEmptyAsync<TBody, TOutcome>(
        string path,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(HttpMethod.Post, path, null, NoHeaders, responseType, onSuccess, cancellationToken);

    public Task<TOutcome> SendBodyAsync<TRequest, TBody, TOutcome>(
        HttpMethod method,
        string path,
        TRequest request,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendJsonAsync(method, path, Json(request, requestType), NoHeaders, responseType, onSuccess, cancellationToken);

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
        ArgumentNullException.ThrowIfNull(responseType);
        if (SdkPath.Validate(path) is { } invalid)
        {
            content?.Dispose();
            return TOutcome.FromFailure(invalid);
        }
        using (content)
        {
            var call = SdkOperations.Classify(method, path, headers, content, stream: false);
            using var deadline = Deadline(call, cancellationToken);
            var exchange = await ExchangeAsync(method, path, content, JsonMediaType, headers, call, deadline, buffered: true, cancellationToken).ConfigureAwait(false);
            return exchange switch
            {
                SdkResponse response => await ReadJsonAsync(response, call, deadline, responseType, (body, _) => onSuccess(body), cancellationToken).ConfigureAwait(false),
                ApiFailure failure => TOutcome.FromFailure(failure),
            };
        }
    }

    public async Task<TOutcome> SendRawJsonAsync<TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        Func<ReadOnlyMemory<byte>, HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken = default)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        if (SdkPath.Validate(path) is { } invalid)
        {
            content?.Dispose();
            return TOutcome.FromFailure(invalid);
        }
        using (content)
        {
            var call = SdkOperations.Classify(method, path, NoHeaders, content, stream: false);
            using var deadline = Deadline(call, cancellationToken);
            var exchange = await ExchangeAsync(method, path, content, JsonMediaType, NoHeaders, call, deadline, buffered: true, cancellationToken).ConfigureAwait(false);
            return exchange switch
            {
                SdkResponse response => await ReadRawAsync(response, call, deadline, onSuccess, cancellationToken).ConfigureAwait(false),
                ApiFailure failure => TOutcome.FromFailure(failure),
            };
        }
    }

    public Task<TOutcome> SendReadAsync<TBody, TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        WireRead<TBody> read,
        Func<TBody, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TBody : class
        where TOutcome : ISdkOutcome<TOutcome> =>
        SendRawJsonAsync(
            method,
            path,
            content,
            (utf8, response) => ReadBody(utf8.Span, read) is { } value ? onSuccess(value) : TOutcome.FromFailure(EmptyBody(response)),
            cancellationToken);

    private static TBody? ReadBody<TBody>(ReadOnlySpan<byte> utf8, WireRead<TBody> read)
        where TBody : class
    {
        try
        {
            return read(utf8);
        }
        catch (InvalidOperationException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    public async Task<TOutcome> SendTrackedJsonAsync<TBody, TOutcome>(
        HttpMethod method,
        string path,
        HttpContent? content,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        JsonTypeInfo<TBody> responseType,
        Func<TBody, string?, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        ArgumentNullException.ThrowIfNull(responseType);
        if (SdkPath.Validate(path) is { } invalid)
        {
            content?.Dispose();
            return TOutcome.FromFailure(invalid);
        }
        using (content)
        {
            var call = SdkOperations.Classify(method, path, headers, content, stream: false);
            using var deadline = Deadline(call, cancellationToken);
            var exchange = await ExchangeAsync(method, path, content, JsonMediaType, headers, call, deadline, buffered: true, cancellationToken).ConfigureAwait(false);
            return exchange switch
            {
                SdkResponse response => await ReadJsonAsync(
                    response,
                    call,
                    deadline,
                    responseType,
                    (body, message) => onSuccess(body, BookmarkOf(message)),
                    cancellationToken).ConfigureAwait(false),
                ApiFailure failure => TOutcome.FromFailure(failure),
            };
        }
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
        using (content)
        {
            return await StreamAsync(HttpMethod.Post, path, content, accept, NoHeaders, onSuccess, allowNotModified: false, cancellationToken).ConfigureAwait(false);
        }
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
        return await StreamAsync(method, path, null, accept, headers, onSuccess, allowNotModified, cancellationToken).ConfigureAwait(false);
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
        var call = SdkOperations.Classify(HttpMethod.Head, path, headers, null, stream: false);
        using var deadline = Deadline(call, cancellationToken);
        var exchange = await ExchangeAsync(HttpMethod.Head, path, null, "*/*", headers, call, deadline, buffered: false, cancellationToken).ConfigureAwait(false);
        return exchange switch
        {
            SdkResponse response => await ReadHeadAsync(response, call, deadline, onSuccess, cancellationToken).ConfigureAwait(false),
            ApiFailure failure => TOutcome.FromFailure(failure),
        };
    }

    public Uri ResolveUri(string path) => new(baseAddress, path);

    internal static string? BookmarkOf(HttpResponseMessage response) =>
        response.Headers.NonValidated.TryGetValues(CausalBookmark.HeaderName, out var values) ? FirstHeaderValue(values) : null;

    internal static string? RequestIdOf(HttpResponseMessage response) =>
        response.Headers.NonValidated.TryGetValues(RequestIdHeader, out var values) ? FirstHeaderValue(values) : null;

    private static string? FirstHeaderValue(HeaderStringValues values)
    {
        foreach (var value in values)
        {
            return value;
        }
        return null;
    }

    internal static JsonWriterOptions WriterOptions(JsonSerializerOptions options) => new()
    {
        Encoder = options.Encoder,
        Indented = options.WriteIndented,
        MaxDepth = options.MaxDepth,
    };

    private SdkDeadline Deadline(SdkCall call, CancellationToken cancellationToken) =>
        new(timeProvider, call.Duration, policy.WindowOf(call.Duration), cancellationToken);

    private async Task<ApiFailure> ReadFailureAsync(HttpResponseMessage response, SdkCall call, SdkDeadline deadline, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var buffer = ArrayPool<byte>.Shared.Rent(MaxErrorBodyBytes);
        string code;
        string message;
        string? requestId;
        IReadOnlyList<string>? databases;
        ApiErrorOperation? operation;
        try
        {
            var total = await ReadErrorBytesAsync(response, buffer, MaxErrorBodyBytes, deadline, cancellationToken).ConfigureAwait(false);
            var span = buffer.AsSpan(0, total);
            var body = ParseErrorBody(span);
            code = FirstText(body?.Code, body?.OAuthCode, body?.NestedCode) is { Length: > 0 } explicitCode ? explicitCode : ApiFailureExtensions.FallbackCode(status);
            message = FirstText(body?.Message, body?.NestedMessage, body?.ErrorDescription, body?.Detail, body?.Title, response.ReasonPhrase)
                ?? (PlainText(span) is { } plain ? plain : string.Create(CultureInfo.InvariantCulture, $"HTTP {status}"));
            requestId = FirstText(body?.RequestId, RequestIdOf(response));
            databases = body?.Databases;
            operation = body?.FailedOperation;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        var retryAfter = RetryAfter(response) is { } after ? (int?)Math.Ceiling(after.TotalSeconds) : null;
        return ApiFailureExtensions.FromStatus(status, code, message, requestId, retryAfter, call.Idempotent, RegionOf(response), FailoverOf(response), databases, operation);
    }

    private static string? RegionOf(HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues(EdgeHeaders.Region, out var values))
        {
            return null;
        }
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        return null;
    }

    private static List<string>? FailoverOf(HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues(EdgeHeaders.Failover, out var values))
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

    private static async Task<int> ReadErrorBytesAsync(
        HttpResponseMessage response,
        byte[] buffer,
        int maxBytes,
        SdkDeadline deadline,
        CancellationToken cancellationToken)
    {
        var total = 0;
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                while (total < maxBytes)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), deadline.Token).ConfigureAwait(false);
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
        return total;
    }

    private static SdkErrorBody? ParseErrorBody(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 0 || utf8[0] != (byte)'{')
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(utf8, SdkWireJsonContext.Default.SdkErrorBody);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? PlainText(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            return null;
        }
        var trimmed = Encoding.UTF8.GetString(utf8).Trim();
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
