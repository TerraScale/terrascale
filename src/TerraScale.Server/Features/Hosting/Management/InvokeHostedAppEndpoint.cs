using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

public sealed class InvokeHostedAppEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppReleaseStore? releases = null,
    ResolveAppLimits? resolveLimits = null,
    AppExecutor? executor = null,
    AppOrigins? origins = null,
    AppLogStream? logs = null,
    TimeProvider? time = null)
    : Endpoint<InvokeHostedAppRequest, IResult>
{
    private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS",
    };

    private static readonly HashSet<string> DroppedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection", "keep-alive", "proxy-authenticate", "proxy-authorization",
        "te", "trailers", "transfer-encoding", "upgrade",
        "content-length", "cookie", "set-cookie", "host",
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/invoke");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Invoke app for testing");
        Description("Invokes the app's active release directly with a synthetic HTTP request or named export. Returns status, headers, body, active version and duration. Bodies and headers are never logged or audited. Requires Admin, or apps:invoke for API keys.");
        Produces<InvokeHostedAppResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiError>(StatusCodes.Status504GatewayTimeout);
    }

    public override ValueTask<IResult> HandleAsync(InvokeHostedAppRequest request, CancellationToken cancellationToken)
    {
        if (releases is null || resolveLimits is null || executor is null || origins is null || time is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, releases, async (key, record) =>
        {
            if (request.ExpectedVersion is not null)
            {
                if (!AppOrigins.IsValidVersion(request.ExpectedVersion))
                {
                    return AppManagementSupport.BadRequest("expectedVersion must be a lowercase SHA-256 digest.");
                }

                if (!string.Equals(record.Version, request.ExpectedVersion, StringComparison.Ordinal))
                {
                    return AppManagementSupport.Conflict("app_conflict", "The active release version does not match expectedVersion.");
                }
            }

            var method = string.IsNullOrWhiteSpace(request.Method) ? "POST" : request.Method.Trim().ToUpperInvariant();
            if (!AllowedMethods.Contains(method))
            {
                return AppManagementSupport.BadRequest("method must be GET, HEAD, POST, PUT, PATCH, DELETE or OPTIONS.");
            }

            if (string.IsNullOrEmpty(request.Path) || request.Path[0] != '/' || request.Path.Length > 1024)
            {
                return AppManagementSupport.BadRequest("path must start with '/' and be at most 1024 characters.");
            }

            var query = request.Query ?? string.Empty;
            if (query.StartsWith('?'))
            {
                query = query[1..];
            }

            if (query.Length > 4096)
            {
                return AppManagementSupport.BadRequest("query must be at most 4096 characters.");
            }

            var exportName = string.IsNullOrEmpty(request.Export) ? "handle" : request.Export;
            if (!AppManagementSupport.IsValidExportName(exportName))
            {
                return AppManagementSupport.BadRequest("export must match ^[a-z][a-z0-9_]{0,63}$.");
            }

            if (!TryDecodeBody(request.Body, request.BodyEncoding, out var bodyBytes, out var bodyEncodingError))
            {
                return AppManagementSupport.BadRequest(bodyEncodingError);
            }

            if (bodyBytes.Length > AppPlatformLimits.MaxRequestBytes)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", $"Request body exceeds {AppPlatformLimits.MaxRequestBytes} bytes.");
            }

            var manifestResult = await AppManagementSupport.LoadActiveManifestAsync(record, resolveLimits, cancellationToken).ConfigureAwait(false);
            if (manifestResult is not AppManifest manifest)
            {
                return AppEndpointSupport.Error(manifestResult switch
                {
                    HostingError error => error,
                    AppManifest => HostingError.Failed(),
                });
            }

            var active = record.Releases[0];
            if (active.ModuleSha256 is null)
            {
                return AppManagementSupport.Conflict("needs_redeploy", "This app must be redeployed before invoking it.");
            }

            var headers = SanitizeHeaders(request.Headers);
            var now = time.GetUtcNow();
            var timeout = TimeSpan.FromMilliseconds(manifest.Limits.TimeoutMs);
            var invocation = new AppInvocation(key, active.Version, manifest, AppTrigger.Http, null, null, now + timeout);
            var uri = new Uri(origins.Url(key), UriKind.Absolute);
            var meta = JsonSerializer.SerializeToElement(
                new
                {
                    id = invocation.Id,
                    method,
                    path = request.Path,
                    query,
                    headers,
                    cookies = new Dictionary<string, string>(StringComparer.Ordinal),
                    host = uri.Host,
                    scheme = uri.Scheme,
                    mount = "",
                    ip = "127.0.0.1",
                    app = key.Name,
                    version = active.Version,
                    tenant = (object?)null,
                    user = (object?)null,
                    uploads = Array.Empty<object>(),
                    fields = new Dictionary<string, string>(StringComparer.Ordinal),
                    time = now.ToString("O", CultureInfo.InvariantCulture),
                },
                HostingJson.Options);

            var source = new AppModuleSource(key, active.Version, active.ModuleSha256, manifest);
            var watch = Stopwatch.StartNew();
            var result = await executor.InvokeAsync(invocation, source, new AppCall(exportName, meta, bodyBytes), cancellationToken).ConfigureAwait(false);
            watch.Stop();
            var durationMs = (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);

            switch (result)
            {
                case AppCallOutput output:
                    var status = ReadStatus(output.Meta);
                    var responseHeaders = ReadResponseHeaders(output.Meta);
                    var (bodyText, encoding) = EncodeResponseBody(output.Body, responseHeaders);
                    logs?.RecordCall(key, method, request.Path, status, durationMs, AppTrigger.Http, active.Version, status >= 400 ? "http_error" : null);
                    var response = new InvokeHostedAppResponse(status, responseHeaders, bodyText, encoding, active.Version, durationMs);
                    return await audit.RecordedAsync(
                        HttpContext,
                        Results.Json(response, HostingJson.Options),
                        key.ProjectId,
                        AuditActions.AppInvoked,
                        AuditTargets.App,
                        key.Name,
                        AuditStore.Details(
                            ("method", method),
                            ("path", request.Path),
                            ("status", status.ToString(CultureInfo.InvariantCulture)),
                            ("version", active.Version))).ConfigureAwait(false);
                case HostingError error:
                    logs?.RecordCall(key, method, request.Path, error.Status, durationMs, AppTrigger.Http, active.Version, error.Code);
                    return AppEndpointSupport.Error(error);
            }

            return AppEndpointSupport.Error(HostingError.Failed());
        }, cancellationToken);
    }

    private static bool TryDecodeBody(string? body, string? encoding, out byte[] bytes, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrEmpty(body))
        {
            bytes = [];
            return true;
        }

        if (string.IsNullOrEmpty(encoding) || string.Equals(encoding, "utf8", StringComparison.OrdinalIgnoreCase))
        {
            bytes = Encoding.UTF8.GetBytes(body);
            return true;
        }

        if (string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                bytes = Convert.FromBase64String(body);
                return true;
            }
            catch (FormatException)
            {
                bytes = [];
                error = "body is not valid base64.";
                return false;
            }
        }

        bytes = [];
        error = "bodyEncoding must be utf8 or base64.";
        return false;
    }

    private static List<string[]> SanitizeHeaders(IReadOnlyList<string[]>? headers)
    {
        var result = new List<string[]>();
        if (headers is null)
        {
            return result;
        }

        for (var i = 0; i < headers.Count && result.Count < 100; i++)
        {
            var pair = headers[i];
            if (pair is not { Length: 2 } || string.IsNullOrWhiteSpace(pair[0]))
            {
                continue;
            }

            var name = pair[0].Trim().ToLowerInvariant();
            if (DroppedHeaders.Contains(name) || name.StartsWith("x-ts-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add([name, pair[1] ?? string.Empty]);
        }

        return result;
    }

    private static int ReadStatus(JsonElement meta) =>
        meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty("status", out var statusEl)
        && statusEl.ValueKind == JsonValueKind.Number
        && statusEl.TryGetInt32(out var status)
        && status is >= 100 and <= 599
            ? status
            : StatusCodes.Status200OK;

    private static List<string[]> ReadResponseHeaders(JsonElement meta)
    {
        var result = new List<string[]>();
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("headers", out var headersEl)
            || headersEl.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in headersEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2)
            {
                continue;
            }

            var name = item[0].ValueKind == JsonValueKind.String ? item[0].GetString() : null;
            var value = item[1].ValueKind == JsonValueKind.String ? item[1].GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var lower = name.Trim().ToLowerInvariant();
            if (DroppedHeaders.Contains(lower) || lower.StartsWith("x-ts-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add([lower, value ?? string.Empty]);
        }

        return result;
    }

    private static (string Body, string Encoding) EncodeResponseBody(ReadOnlyMemory<byte> body, List<string[]> headers)
    {
        if (body.IsEmpty)
        {
            return (string.Empty, "utf8");
        }

        var span = body.Span;
        var contentType = headers.FirstOrDefault(static h => string.Equals(h[0], "content-type", StringComparison.OrdinalIgnoreCase))?[1];
        var looksBinary = contentType is not null
            && !contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            && !contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            && !contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            && !contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase)
            && !contentType.Contains("svg", StringComparison.OrdinalIgnoreCase);

        if (!looksBinary)
        {
            try
            {
                return (StrictUtf8.GetString(span), "utf8");
            }
            catch (DecoderFallbackException)
            {
            }
        }

        return (Convert.ToBase64String(span), "base64");
    }
}
