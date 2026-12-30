using System.Globalization;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Hosting;
using TerraScale.Server.Features.Files;

namespace TerraScale.Server.Infrastructure;

public sealed record SecurityConfig(int AuthRateLimitPerMinute, long MaxObjectBytes)
{
    public const int DefaultAuthRateLimitPerMinute = 60;
    public const int DefaultStripeWebhookRateLimitPerMinute = 600;
    public const long DefaultMaxObjectBytes = 104_857_600L;

    private readonly int _loginEmailRateLimitPerMinute;

    public int LoginEmailRateLimitPerMinute
    {
        get => _loginEmailRateLimitPerMinute > 0 ? _loginEmailRateLimitPerMinute : AuthRateLimitPerMinute * 2;
        init => _loginEmailRateLimitPerMinute = value;
    }

    public int StripeWebhookRateLimitPerMinute { get; init; } = DefaultStripeWebhookRateLimitPerMinute;

    public static SecurityConfig FromEnvironment() =>
        new(
            ReadPositiveInt("TS_AUTH_RATE_LIMIT_PER_MINUTE", DefaultAuthRateLimitPerMinute),
            ReadPositiveLong("TS_MAX_OBJECT_BYTES", DefaultMaxObjectBytes))
        {
            LoginEmailRateLimitPerMinute = ReadPositiveInt("TS_LOGIN_EMAIL_RATE_LIMIT_PER_MINUTE", 0),
            StripeWebhookRateLimitPerMinute = ReadPositiveInt("TS_STRIPE_WEBHOOK_RATE_LIMIT_PER_MINUTE", DefaultStripeWebhookRateLimitPerMinute),
        };

    private static int ReadPositiveInt(string name, int fallback) =>
        Environment.GetEnvironmentVariable(name) is not { Length: > 0 } raw
            ? fallback
            : int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : throw new InvalidOperationException($"{name} must be a positive integer, not '{raw}'.");

    private static long ReadPositiveLong(string name, long fallback) =>
        Environment.GetEnvironmentVariable(name) is not { Length: > 0 } raw
            ? fallback
            : long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : throw new InvalidOperationException($"{name} must be a positive integer, not '{raw}'.");
}

public static class RequestBodyLimits
{
    public const long GlobalBytes = 2L * 1024 * 1024;
    public const long AuthBytes = 32L * 1024;
    public const long StripeWebhookBytes = 256L * 1024;
    public const long UploadOverheadBytes = 1L * 1024 * 1024;

    public static long UploadBytes(long maxObjectBytes) =>
        maxObjectBytes >= long.MaxValue - UploadOverheadBytes ? long.MaxValue : Math.Max(0, maxObjectBytes) + UploadOverheadBytes;

    public static long For(HttpRequest request, long maxObjectBytes)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = request.Path.Value ?? string.Empty;
        return IsUploadRoute(request) ? UploadBytes(maxObjectBytes) : NonUploadLimit(request.Method, path);
    }

    internal static long NonUploadLimit(string method, string path)
    {
        if (StartsWith(path, "/v2/ts/") && path.Contains("/blobs/uploads/", StringComparison.Ordinal))
        {
            return 512L * 1024 * 1024;
        }

        if (StartsWith(path, "/v2/ts/") && path.Contains("/manifests/", StringComparison.Ordinal))
        {
            return 2L * 1024 * 1024;
        }

        if (HttpMethods.IsPut(method) && path.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase) && (path.Contains("/apps/", StringComparison.OrdinalIgnoreCase) || path.Contains("/asset-bundles/", StringComparison.OrdinalIgnoreCase)) && path.Contains("/blobs/", StringComparison.OrdinalIgnoreCase))
        {
            return AppPlatformLimits.MaxAssetBundleBytes;
        }

        if (HttpMethods.IsPost(method) && path.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase)
            && ((path.Contains("/apps/", StringComparison.OrdinalIgnoreCase) && (path.EndsWith("/releases", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/previews", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/rollout", StringComparison.OrdinalIgnoreCase)))
                || (path.Contains("/asset-bundles/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/versions", StringComparison.OrdinalIgnoreCase))))
        {
            return AppReleaseLimits.MaxAssetIndexBytes;
        }

        if (path.Equals("/app/_/apps/deploy", StringComparison.OrdinalIgnoreCase))
        {
            return HostingLimits.MaxComponentBytes + 64L * 1024;
        }

        if (HttpMethods.IsPost(method) && IsFunctionVersionUploadPath(path))
        {
            return Features.Functions.VersionUpload.MaxBodyBytes;
        }

        if (StartsWith(path, "/billing/webhook"))
        {
            return StripeWebhookBytes;
        }

        if (StartsWith(path, "/auth/") || StartsWith(path, "/oauth/"))
        {
            return AuthBytes;
        }

        if (LargeWrites.IsLargeWriteRoute(method, path))
        {
            return LargeWrites.MaxBodyBytes;
        }

        return GlobalBytes;
    }

    public static bool IsUploadRoute(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = request.Path.Value ?? string.Empty;
        return StartsWith(path, "/internal/replication/")
            || StartsWith(path, "/internal/strong/")
            || (HttpMethods.IsPost(request.Method) && StartsWith(path, "/app/_/files/") && path.EndsWith("/upload", StringComparison.OrdinalIgnoreCase))
            || (HttpMethods.IsPost(request.Method) && path.EndsWith("/queues/import", StringComparison.OrdinalIgnoreCase) && (StartsWith(path, "/databases/") || StartsWith(path, "/projects/")))
            || (HttpMethods.IsPut(request.Method) && IsObjectPath(path));
    }

    private static bool IsFunctionVersionUploadPath(string path)
    {
        var span = path.AsSpan().TrimEnd('/');
        if (span.IsEmpty || span[0] != '/')
        {
            return false;
        }

        Span<Range> segments = stackalloc Range[7];
        var count = span.Split(segments, '/', StringSplitOptions.None);
        return (count == 4
                && span[segments[1]].Equals("functions", StringComparison.OrdinalIgnoreCase)
                && span[segments[2]].Length > 0
                && span[segments[3]].Equals("versions", StringComparison.OrdinalIgnoreCase))
            || (count == 6
                && span[segments[1]].Equals("projects", StringComparison.OrdinalIgnoreCase)
                && span[segments[2]].Length > 0
                && span[segments[3]].Equals("functions", StringComparison.OrdinalIgnoreCase)
                && span[segments[4]].Length > 0
                && span[segments[5]].Equals("versions", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsObjectPath(string path)
    {
        var span = path.AsSpan();
        if (span.IsEmpty || span[0] != '/')
        {
            return false;
        }

        Span<Range> segments = stackalloc Range[6];
        var count = span.Split(segments, '/', StringSplitOptions.None);
        if (count < 4 || !span[segments[0]].IsEmpty)
        {
            return false;
        }

        if (span[segments[1]].Equals("buckets", StringComparison.OrdinalIgnoreCase))
        {
            Span<Range> shortSegments = stackalloc Range[4];
            var shortCount = span.Split(shortSegments, '/', StringSplitOptions.None);
            return shortCount == 4
                && !span[shortSegments[2]].IsEmpty
                && span[shortSegments[3]].StartsWith("objects/", StringComparison.OrdinalIgnoreCase);
        }

        return count == 6
            && span[segments[1]].Equals("projects", StringComparison.OrdinalIgnoreCase)
            && !span[segments[2]].IsEmpty
            && span[segments[3]].Equals("buckets", StringComparison.OrdinalIgnoreCase)
            && !span[segments[4]].IsEmpty
            && span[segments[5]].StartsWith("objects/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool StartsWith(string path, string prefix) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}

public sealed class HttpHardeningMiddleware(RequestDelegate next, ServerConfig config, SecurityConfig security, TimeProvider time)
{
    public const string CorsPolicyName = "terrascale";

    internal static readonly object TranslatedHeadItemKey = new();

    public static readonly string[] ExposedHeaders =
    [
        "X-TerraScale-Bookmark",
        "CF-Cache-Status",
        "X-TerraScale-Regions",
        ReadCacheHeaders.ReadTokenHeader,
        "X-Request-ID",
        "X-TerraScale-Sha256",
        "Content-Disposition",
        "ETag",
        "Last-Modified",
        "Content-Range",
        "Accept-Ranges",
    ];

    public const string PublicRequestHeader = "X-TS-Public";
    private const string NoStore = "no-store";
    private const string NoIndexValue = "noindex, nofollow";
    private const string FrameAncestorsNone = "frame-ancestors 'none'";
    private const string HstsValue = "max-age=31536000; includeSubDomains; preload";
    private const string PermissionsPolicyValue = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    private const string CoopValue = "same-origin-allow-popups";
    private const string CorpSameSite = "same-site";
    private const string CorpCrossOrigin = "cross-origin";

    public static bool IsPublicForwarded(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Headers.TryGetValue(PublicRequestHeader, out var values) && values.Count > 0;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var path = request.Path.Value ?? "/";
        var isInternalPath = request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase);
        var isPublicForwarded = IsPublicForwarded(request);
        if (isInternalPath
            && (isPublicForwarded || (config.InternalPort is { } internalPort && context.Connection.LocalPort != internalPort)))
        {
            return RejectAsync(context, StatusCodes.Status404NotFound, "not_found", "The resource was not found.");
        }

        var isUpload = RequestBodyLimits.IsUploadRoute(request);
        var limit = isUpload
            ? RequestBodyLimits.UploadBytes(security.MaxObjectBytes)
            : RequestBodyLimits.NonUploadLimit(request.Method, path);
        if (request.ContentLength is { } declared && declared > limit && !isUpload)
        {
            return RejectBodyAsync(context, declared, limit);
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize
            && bodySize.MaxRequestBodySize != limit)
        {
            bodySize.MaxRequestBodySize = limit;
        }

        if (!isPublicForwarded
            && config.InternalPort is { } peerPort
            && context.Connection.LocalPort == peerPort
            && isInternalPath)
        {
            context.Response.Headers.CacheControl = NoStore;
            return InvokeNextAsync(context, path);
        }

        var noIndex = IsNoIndexRoute(path);
        var isAlwaysNoStore = IsAlwaysNoStoreApiRoute(path);
        if (isAlwaysNoStore || IsProtectedApiRoute(path))
        {
            ApplyBaselineHeaders(context.Response, "strict-origin-when-cross-origin", CorpCrossOrigin);
            var headers = context.Response.Headers;
            headers.XFrameOptions = "DENY";
            headers.ContentSecurityPolicy = FrameAncestorsNone;
            if (noIndex)
            {
                headers["X-Robots-Tag"] = NoIndexValue;
            }

            if (isAlwaysNoStore || HasAuthOrSessionCookie(request))
            {
                headers.CacheControl = NoStore;
            }
            else if (headers.CacheControl.Count == 0
                || !string.Equals(headers.CacheControl[0], NoStore, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.OnStarting(static state =>
                {
                    var response = (HttpResponse)state;
                    if (response.StatusCode >= StatusCodes.Status500InternalServerError)
                    {
                        ReadCacheHeaders.ApplyNoStore(response);
                    }

                    return Task.CompletedTask;
                }, context.Response);
            }

            return InvokeNextAsync(context, path);
        }

        var isStaticFont = IsStaticFontRoute(path);
        var sensitiveRequest = !isStaticFont && IsSensitiveRequest(request, path);
        var framedRoute = IsFrameProtectedRoute(path);
        var corpValue = ResourcePolicyFor(path);
        context.Response.OnStarting(() =>
        {
            ApplyHeaders(context.Response, sensitiveRequest, framedRoute, isStaticFont, noIndex, ReferrerPolicyFor(path), corpValue);
            return Task.CompletedTask;
        });
        return InvokeNextAsync(context, path);
    }

    private Task InvokeNextAsync(HttpContext context, string path) =>
        HttpMethods.IsHead(context.Request.Method) && IsHeadToGetRoute(path)
            ? InvokeHeadAsGetAsync(context)
            : next(context);

    private async Task InvokeHeadAsGetAsync(HttpContext context)
    {
        var originalMethod = context.Request.Method;
        using var counting = new CountingNullStream();
        var originalFeature = context.Features.Get<IHttpResponseBodyFeature>();
        if (originalFeature is null)
        {
            var originalBody = context.Response.Body;
            context.Items[TranslatedHeadItemKey] = true;
            context.Request.Method = HttpMethods.Get;
            context.Response.Body = counting;
            try
            {
                await next(context);
            }
            finally
            {
                context.Items.Remove(TranslatedHeadItemKey);
                context.Request.Method = originalMethod;
                context.Response.Body = originalBody;
            }

            ApplyHeadContentLength(context.Response, counting.BytesWritten);
            return;
        }

        var headFeature = new HeadResponseBodyFeature(originalFeature, counting);
        context.Items[TranslatedHeadItemKey] = true;
        context.Request.Method = HttpMethods.Get;
        context.Features.Set<IHttpResponseBodyFeature>(headFeature);
        try
        {
            await next(context);
        }
        finally
        {
            context.Items.Remove(TranslatedHeadItemKey);
            context.Request.Method = originalMethod;
            context.Features.Set(originalFeature);
            await headFeature.CompleteAsync();
        }

        ApplyHeadContentLength(context.Response, counting.BytesWritten);
    }

    private static void ApplyHeadContentLength(HttpResponse response, long bytesWritten)
    {
        if (!response.HasStarted
            && response.ContentLength is null
            && bytesWritten > 0
            && response.StatusCode is >= StatusCodes.Status200OK and < StatusCodes.Status300MultipleChoices
            && response.StatusCode != StatusCodes.Status204NoContent)
        {
            response.ContentLength = bytesWritten;
        }
    }

    private void ApplyBaselineHeaders(HttpResponse response, string referrerPolicy, string corpValue)
    {
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = referrerPolicy;
        headers["Permissions-Policy"] = PermissionsPolicyValue;
        headers["Cross-Origin-Opener-Policy"] = CoopValue;
        headers["Cross-Origin-Resource-Policy"] = corpValue;
        if (config.PublicUrlIsHttps)
        {
            headers.StrictTransportSecurity = HstsValue;
        }
    }

    private static string ReferrerPolicyFor(string path) =>
        IsAuthRoute(path) ? "no-referrer" : IsAccountEmailPage(path) ? "same-origin" : "strict-origin-when-cross-origin";

    private static string ResourcePolicyFor(string path) =>
        IsPublicCrossOriginResource(path) ? CorpCrossOrigin : CorpSameSite;

    private void ApplyHeaders(
        HttpResponse response,
        bool sensitiveRequest,
        bool framedRoute,
        bool isStaticFont,
        bool noIndex,
        string referrerPolicy,
        string corpValue)
    {
        var headers = response.Headers;
        if (!headers.ContainsKey("X-Content-Type-Options"))
        {
            headers.XContentTypeOptions = "nosniff";
        }

        if (!headers.ContainsKey("Referrer-Policy"))
        {
            headers["Referrer-Policy"] = referrerPolicy;
        }

        if (!headers.ContainsKey("Permissions-Policy"))
        {
            headers["Permissions-Policy"] = PermissionsPolicyValue;
        }

        if (!headers.ContainsKey("Cross-Origin-Opener-Policy"))
        {
            headers["Cross-Origin-Opener-Policy"] = CoopValue;
        }

        if (!headers.ContainsKey("Cross-Origin-Resource-Policy"))
        {
            headers["Cross-Origin-Resource-Policy"] = corpValue;
        }

        if (config.PublicUrlIsHttps && !headers.ContainsKey("Strict-Transport-Security"))
        {
            headers.StrictTransportSecurity = HstsValue;
        }

        if (noIndex && !headers.ContainsKey("X-Robots-Tag"))
        {
            headers["X-Robots-Tag"] = NoIndexValue;
        }

        var isHtml = response.ContentType is { } contentType && contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
        if (framedRoute || isHtml)
        {
            if (!headers.ContainsKey("X-Frame-Options"))
            {
                headers.XFrameOptions = "DENY";
            }

            var csp = headers.ContentSecurityPolicy.ToString();
            if (csp.Length == 0)
            {
                headers.ContentSecurityPolicy = FrameAncestorsNone;
            }
            else if (!csp.Contains("frame-ancestors", StringComparison.OrdinalIgnoreCase))
            {
                headers.ContentSecurityPolicy = csp.TrimEnd().TrimEnd(';') + "; " + FrameAncestorsNone;
            }
        }

        if (isStaticFont
            && response.StatusCode is (>= StatusCodes.Status200OK and < StatusCodes.Status300MultipleChoices) or StatusCodes.Status304NotModified)
        {
            headers.CacheControl = "public, max-age=31536000, immutable";
        }
        else if (!headers.ContainsKey("Cache-Control")
            && (sensitiveRequest || response.StatusCode >= StatusCodes.Status500InternalServerError))
        {
            headers.CacheControl = NoStore;
        }
    }

    private static bool IsStaticFontRoute(string path) =>
        path.StartsWith("/fonts/", StringComparison.OrdinalIgnoreCase);

    private static bool IsPublicCrossOriginResource(string path) =>
        IsStaticFontRoute(path)
        || path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/apple-touch-icon.png", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/site.webmanifest", StringComparison.OrdinalIgnoreCase)
        || IsAuthRoute(path)
        || MatchesApiRoot(path, "/openapi")
        || string.Equals(path, "/openapi.json", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase);

    private static bool IsHeadToGetRoute(string path) =>
        path is "/" or ""
        || MatchesApiRoot(path, "/docs")
        || MatchesApiRoot(path, "/api/docs")
        || MatchesApiRoot(path, "/openapi")
        || string.Equals(path, "/openapi.json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/billing/plans", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/discovery", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/regions", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/login", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/register", StringComparison.OrdinalIgnoreCase)
        || IsAccountEmailPage(path)
        || string.Equals(path, "/terms", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/privacy", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/security", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase);

    private static bool IsNoIndexRoute(string path) =>
        MatchesApiRoot(path, "/app")
        || path.StartsWith("/login", StringComparison.OrdinalIgnoreCase)
        || MatchesApiRoot(path, "/register")
        || string.Equals(path, "/logout", StringComparison.OrdinalIgnoreCase)
        || IsAccountEmailPage(path)
        || MatchesApiRoot(path, "/billing")
        || MatchesApiRoot(path, "/databases")
        || IsProjectDatabaseRoute(path);

    private static bool IsProjectDatabaseRoute(string path)
    {
        if (!path.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = path.AsSpan("/projects/".Length);
        var slash = rest.IndexOf('/');
        if (slash <= 0)
        {
            return false;
        }

        var tail = rest[(slash + 1)..];
        return tail.Equals("databases", StringComparison.OrdinalIgnoreCase)
            || tail.StartsWith("databases/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlwaysNoStoreApiRoute(string path) =>
        MatchesApiRoot(path, "/mcp")
        || string.Equals(path, "/discovery", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/ready", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/regions", StringComparison.OrdinalIgnoreCase);

    private static bool IsProtectedApiRoute(string path) =>
        MatchesApiRoot(path, "/projects")
        || MatchesApiRoot(path, "/databases")
        || MatchesApiRoot(path, "/buckets")
        || MatchesApiRoot(path, "/webhooks")
        || MatchesApiRoot(path, "/audit")
        || MatchesApiRoot(path, "/events")
        || MatchesApiRoot(path, "/billing")
        || MatchesApiRoot(path, "/analytics")
        || MatchesApiRoot(path, "/queues")
        || MatchesApiRoot(path, "/queue-metrics");

    private static bool MatchesApiRoot(string path, string root) =>
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
        || (path.Length > root.Length
            && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && path[root.Length] == '/');

    private static bool HasAuthOrSessionCookie(HttpRequest request) =>
        request.Headers.ContainsKey("Authorization")
        || request.Headers.ContainsKey(ReadCacheHeaders.EdgeAuthHeader)
        || (request.Headers.Cookie.Count > 0 && request.Cookies.ContainsKey(RequestAuth.SessionCookieName))
        || FileLinks.IsPresent(request);

    private static bool IsSensitiveRequest(HttpRequest request, string path) =>
        HasAuthOrSessionCookie(request)
        || IsAuthRoute(path)
        || IsAccountEmailPage(path)
        || path.StartsWith("/billing/", StringComparison.OrdinalIgnoreCase)
        || request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuthRoute(string path) =>
        path.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/oauth/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/auth", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/oauth", StringComparison.OrdinalIgnoreCase);

    private static bool IsAccountEmailPage(string path) =>
        string.Equals(path, "/forgot-password", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/reset-password", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/verify-email", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/login/code", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/login/magic", StringComparison.OrdinalIgnoreCase);

    private static bool IsFrameProtectedRoute(string path) =>
        path is "/" or ""
        || IsAccountEmailPage(path)
        || string.Equals(path, "/login", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/login/mfa", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/register", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/logout", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/app", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/app/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/docs", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/docs/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/terms", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/privacy", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/security", StringComparison.OrdinalIgnoreCase)
        || IsAuthRoute(path);

    private async Task RejectBodyAsync(HttpContext context, long declared, long limit)
    {
        await RefusedBody.DiscardAsync(context, declared, time);
        await RejectAsync(context, StatusCodes.Status413PayloadTooLarge, "payload_too_large", string.Create(CultureInfo.InvariantCulture, $"The request body is {declared} bytes; this endpoint accepts at most {limit} bytes."));
    }

    private async Task RejectAsync(HttpContext context, int statusCode, string code, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers.CacheControl = NoStore;
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers.ContentSecurityPolicy = FrameAncestorsNone;
        var path = context.Request.Path.Value ?? "/";
        ApplyBaselineHeaders(context.Response, ReferrerPolicyFor(path), ResourcePolicyFor(path));
        await context.Response.WriteAsJsonAsync(
            new ApiError(code, message, context.TraceIdentifier),
            ServerJson.Options,
            context.RequestAborted);
    }

    private sealed class HeadResponseBodyFeature(IHttpResponseBodyFeature inner, CountingNullStream stream) : IHttpResponseBodyFeature
    {
        private PipeWriter? writer;

        public Stream Stream => stream;

        public PipeWriter Writer => writer ??= PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));

        public void DisableBuffering() => inner.DisableBuffering();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        {
            if (count is { } explicitCount)
            {
                stream.AddLength(explicitCount);
            }
            else if (File.Exists(path))
            {
                var remaining = new FileInfo(path).Length - offset;
                if (remaining > 0)
                {
                    stream.AddLength(remaining);
                }
            }

            return Task.CompletedTask;
        }

        public async Task CompleteAsync()
        {
            if (writer is { } activeWriter)
            {
                writer = null;
                await activeWriter.CompleteAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class CountingNullStream : Stream
    {
        private long bytesWritten;

        public long BytesWritten => bytesWritten;

        public void AddLength(long length)
        {
            if (length > 0)
            {
                bytesWritten += length;
            }
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => bytesWritten;

        public override long Position
        {
            get => bytesWritten;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => bytesWritten += count;

        public override void Write(ReadOnlySpan<byte> buffer) => bytesWritten += buffer.Length;

        public override void WriteByte(byte value) => bytesWritten++;

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            bytesWritten += count;
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            bytesWritten += buffer.Length;
            return ValueTask.CompletedTask;
        }
    }
}
