using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Net.Http.Headers;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Traces;

namespace TerraScale.Server.Features.Hosting.Outbound;

public sealed class HttpFetchModule(IAppOutbound outbound, TimeProvider timeProvider) : IAppHostModule
{
    public const string ModuleName = "ts_http_fetch";
    public const int MaxUrlChars = 2048;
    public const int MaxHeaders = 64;
    public const int MaxHeaderNameBytes = 128;
    public const int MaxHeaderValueBytes = 8 * 1024;
    public const int MaxTotalHeaderBytes = 64 * 1024;
    public const int MaxSecretNameChars = 64;
    public const int MaxRequestBodyBytes = AppPlatformLimits.MaxHostCallBytes;

    private const int ReadChunkBytes = 32 * 1024;

    private static readonly HashSet<string> AllowedMethods = new(StringComparer.Ordinal)
    {
        "GET",
        "HEAD",
        "POST",
        "PUT",
        "PATCH",
        "DELETE",
        "OPTIONS",
    };

    private readonly IAppOutbound outbound = outbound ?? throw new ArgumentNullException(nameof(outbound));
    private readonly TimeProvider timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public string Name => ModuleName;

    public async ValueTask<HostCallResult> CallAsync(
        AppInvocation invocation,
        HostRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Op != "fetch")
        {
            return HostFailure.Invalid("Unsupported operation for ts_http_fetch.");
        }

        var remaining = invocation.Deadline - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero || cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        if (request.Body.Length > MaxRequestBodyBytes)
        {
            return HostFailure.Limit($"The request body exceeds {MaxRequestBodyBytes} bytes.");
        }

        var parsed = ParseRequest(invocation, request, remaining);
        return parsed switch
        {
            HostFailure failure => failure,
            ParsedFetch fetch => await ExecuteAsync(fetch, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<HostCallResult> ExecuteAsync(ParsedFetch fetch, CancellationToken cancellationToken)
    {
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(fetch.Timeout);

        AppOutboundResult sent;
        try
        {
            sent = await outbound.SendAsync(fetch.Request, callCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return HostFailure.Timeout();
        }

        return sent switch
        {
            HostFailure failure => failure,
            HttpResponseMessage response => await ReadResponseAsync(response, callCts.Token).ConfigureAwait(false),
        };
    }

    private static async ValueTask<HostCallResult> ReadResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using (response)
        {
            if (response.Content.Headers.ContentLength > AppPlatformLimits.MaxFetchBytes)
            {
                return HostFailure.Limit($"The response body exceeds {AppPlatformLimits.MaxFetchBytes} bytes.");
            }

            List<string[]> headers = [];
            CollectHeaders(headers, response.Headers);
            CollectHeaders(headers, response.Content.Headers);

            var status = (int)response.StatusCode;
            var metaBytes = JsonSerializer.SerializeToUtf8Bytes(new FetchResultMeta(status, headers), HostingJson.Options);
            if (metaBytes.Length > AppPlatformLimits.MaxMetaBytes)
            {
                return HostFailure.Limit($"The response headers exceed {AppPlatformLimits.MaxMetaBytes} bytes.");
            }

            var initialCapacity = response.Content.Headers.ContentLength is { } len and > 0 and <= AppPlatformLimits.MaxFetchBytes
                ? (int)Math.Min(len, ReadChunkBytes)
                : 0;

            byte[] body;
            var buffer = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var output = new MemoryStream(initialCapacity);
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + read > AppPlatformLimits.MaxFetchBytes)
                    {
                        return HostFailure.Limit($"The response body exceeds {AppPlatformLimits.MaxFetchBytes} bytes.");
                    }

                    output.Write(buffer, 0, read);
                }

                body = output.ToArray();
            }
            catch (OperationCanceledException)
            {
                return HostFailure.Timeout();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                return HostFailure.Upstream("The upstream response stream failed.");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            using var doc = JsonDocument.Parse(metaBytes);
            return new HostAnswer(doc.RootElement.Clone(), body);
        }
    }

    private static ParseResult ParseRequest(AppInvocation invocation, HostRequest request, TimeSpan remaining)
    {
        var meta = request.Meta;
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("Fetch request metadata must be an object.");
        }

        if (!meta.TryGetProperty("url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
        {
            return HostFailure.Invalid("The url field is required.");
        }

        var url = urlElement.GetString();
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlChars)
        {
            return HostFailure.Invalid($"The url must be between 1 and {MaxUrlChars} characters.");
        }

        var method = "GET";
        if (meta.TryGetProperty("method", out var methodElement) && methodElement.ValueKind != JsonValueKind.Null)
        {
            if (methodElement.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid("The method field must be a string.");
            }

            var rawMethod = methodElement.GetString();
            if (string.IsNullOrEmpty(rawMethod) || rawMethod.Length > 16)
            {
                return HostFailure.Invalid("The HTTP method is invalid.");
            }

            var normalized = rawMethod.ToUpperInvariant();
            if (!AllowedMethods.Contains(normalized))
            {
                return HostFailure.Invalid("The HTTP method is not allowed.");
            }

            method = normalized;
        }

        var headerCount = 0;
        var headerBytes = 0;
        List<KeyValuePair<string, string>> headers = [];
        if (meta.TryGetProperty("headers", out var headersElement) && headersElement.ValueKind != JsonValueKind.Null)
        {
            if (ParseHeaders(headersElement, "headers", headers, ref headerCount, ref headerBytes) is { } failure)
            {
                return failure;
            }
        }

        List<KeyValuePair<string, string>> secretHeaders = [];
        if (meta.TryGetProperty("secretHeaders", out var secretHeadersElement) && secretHeadersElement.ValueKind != JsonValueKind.Null)
        {
            if (ParseHeaders(secretHeadersElement, "secretHeaders", secretHeaders, ref headerCount, ref headerBytes) is { } failure)
            {
                return failure;
            }
        }

        var timeout = remaining;
        if (meta.TryGetProperty("timeoutMs", out var timeoutElement) && timeoutElement.ValueKind != JsonValueKind.Null)
        {
            if (timeoutElement.ValueKind != JsonValueKind.Number
                || !timeoutElement.TryGetInt64(out var timeoutMs)
                || timeoutMs <= 0)
            {
                return HostFailure.Invalid("The timeoutMs field must be a positive integer.");
            }

            var requested = timeoutMs > int.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(timeoutMs);
            if (requested < timeout)
            {
                timeout = requested;
            }
        }

        string? clientCertificate = null;
        if (meta.TryGetProperty("clientCertificate", out var certElement) && certElement.ValueKind != JsonValueKind.Null)
        {
            if (certElement.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid("The clientCertificate field must be a string.");
            }

            var certName = certElement.GetString();
            if (string.IsNullOrWhiteSpace(certName) || certName.Length > MaxSecretNameChars)
            {
                return HostFailure.Invalid("The clientCertificate name is invalid.");
            }

            clientCertificate = certName;
        }

        if (!HasHeader(headers, W3cTraceContext.HeaderName)
            && !HasHeader(secretHeaders, W3cTraceContext.HeaderName)
            && AppTraceRecorder.OutboundTraceparent(invocation) is { Length: > 0 } traceparent)
        {
            headers.Add(new KeyValuePair<string, string>(W3cTraceContext.HeaderName, traceparent));
        }

        var outboundRequest = new AppOutboundRequest(
            invocation.Key,
            invocation.Manifest.FetchAllow,
            method,
            url,
            headers,
            secretHeaders,
            clientCertificate,
            request.Body,
            timeout);

        return new ParsedFetch(outboundRequest, timeout);
    }

    private static HostFailure? ParseHeaders(
        JsonElement element,
        string fieldName,
        List<KeyValuePair<string, string>> target,
        ref int totalCount,
        ref int totalBytes)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return HostFailure.Invalid($"The {fieldName} field must be an array of [name, value] pairs.");
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2)
            {
                return HostFailure.Invalid($"Each entry in {fieldName} must be a [name, value] pair.");
            }

            var nameEl = item[0];
            var valueEl = item[1];
            if (nameEl.ValueKind != JsonValueKind.String || valueEl.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid($"Header names and values in {fieldName} must be strings.");
            }

            var name = nameEl.GetString()!;
            var value = valueEl.GetString()!;

            totalCount++;
            if (totalCount > MaxHeaders)
            {
                return HostFailure.Limit($"A request may include at most {MaxHeaders} headers.");
            }

            var nameBytes = Encoding.UTF8.GetByteCount(name);
            if (nameBytes is 0 or > MaxHeaderNameBytes || !IsValidHeaderName(name))
            {
                return HostFailure.Invalid("A header name is invalid.");
            }

            var valueBytes = Encoding.UTF8.GetByteCount(value);
            if (valueBytes > MaxHeaderValueBytes)
            {
                return HostFailure.Limit($"A header value exceeds {MaxHeaderValueBytes} bytes.");
            }

            if (!IsValidHeaderValue(value))
            {
                return HostFailure.Invalid("A header value contains invalid characters.");
            }

            totalBytes += nameBytes + valueBytes;
            if (totalBytes > MaxTotalHeaderBytes)
            {
                return HostFailure.Limit($"Combined headers exceed {MaxTotalHeaderBytes} bytes.");
            }

            target.Add(new KeyValuePair<string, string>(name, value));
        }

        return null;
    }

    private static bool HasHeader(List<KeyValuePair<string, string>> headers, string name)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            if (string.Equals(headers[i].Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidHeaderName(string name)
    {
        foreach (var c in name)
        {
            var ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
            if (!ok)
            {
                return false;
            }
        }

        return name.Length > 0;
    }

    private static bool IsValidHeaderValue(string value)
    {
        foreach (var c in value)
        {
            if (c == '\t')
            {
                continue;
            }

            if (c < 0x20 || c == 0x7f)
            {
                return false;
            }
        }

        return true;
    }

    private static void CollectHeaders(List<string[]> target, HttpHeaders source)
    {
        foreach (var (name, values) in source)
        {
            var lowerName = name.ToLowerInvariant();
            foreach (var value in values)
            {
                target.Add([lowerName, value]);
            }
        }
    }

    private sealed record FetchResultMeta(int Status, IReadOnlyList<string[]> Headers);
    private sealed record ParsedFetch(AppOutboundRequest Request, TimeSpan Timeout);
    private readonly union ParseResult(ParsedFetch, HostFailure);
}
