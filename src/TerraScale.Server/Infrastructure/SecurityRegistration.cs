using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Auth;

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
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;

    private static long ReadPositiveLong(string name, long fallback) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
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
        if (IsUploadRoute(request))
        {
            return UploadBytes(maxObjectBytes);
        }

        if (StartsWith(path, "/billing/webhook"))
        {
            return StripeWebhookBytes;
        }

        if (StartsWith(path, "/auth/") || StartsWith(path, "/oauth/"))
        {
            return AuthBytes;
        }

        return GlobalBytes;
    }

    public static bool IsUploadRoute(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = request.Path.Value ?? string.Empty;
        return StartsWith(path, "/internal/replication/")
            || (HttpMethods.IsPost(request.Method) && StartsWith(path, "/app/_/files/") && path.EndsWith("/upload", StringComparison.OrdinalIgnoreCase))
            || (HttpMethods.IsPut(request.Method) && IsObjectPath(path));
    }

    private static bool IsObjectPath(string path)
    {
        var segments = path.Split('/', 6, StringSplitOptions.None);
        if (segments.Length < 4 || segments[0].Length != 0)
        {
            return false;
        }

        if (string.Equals(segments[1], "buckets", StringComparison.OrdinalIgnoreCase))
        {
            var shortSegments = path.Split('/', 4, StringSplitOptions.None);
            return shortSegments[2].Length > 0
                && shortSegments[3].StartsWith("objects/", StringComparison.OrdinalIgnoreCase);
        }

        return segments.Length == 6
            && string.Equals(segments[1], "projects", StringComparison.OrdinalIgnoreCase)
            && segments[2].Length > 0
            && string.Equals(segments[3], "buckets", StringComparison.OrdinalIgnoreCase)
            && segments[4].Length > 0
            && segments[5].StartsWith("objects/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool StartsWith(string path, string prefix) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}

public sealed class HttpHardeningMiddleware(ServerConfig config, SecurityConfig security)
{
    public const string CorsPolicyName = "terrascale";

    public static readonly string[] ExposedHeaders =
    [
        "X-TerraScale-Bookmark",
        "X-Request-ID",
        "X-TerraScale-Sha256",
        "Content-Disposition",
        "ETag",
        "Last-Modified",
        "Content-Range",
        "Accept-Ranges",
    ];

    private const string NoStore = "no-store";
    private const string FrameAncestorsNone = "frame-ancestors 'none'";
    private const string HstsValue = "max-age=31536000; includeSubDomains";

    public Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var request = context.Request;
        var path = request.Path.Value ?? "/";
        if (config.InternalPort is { } internalPort
            && path.StartsWith("/internal/", StringComparison.OrdinalIgnoreCase)
            && context.Connection.LocalPort != internalPort)
        {
            return RejectAsync(context, StatusCodes.Status404NotFound, "not_found", "The resource was not found.");
        }

        var limit = RequestBodyLimits.For(request, security.MaxObjectBytes);
        if (request.ContentLength is { } declared && declared > limit && !RequestBodyLimits.IsUploadRoute(request))
        {
            return RejectAsync(context, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The request body is larger than this endpoint accepts.");
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        {
            bodySize.MaxRequestBodySize = limit;
        }

        var sensitiveRequest = IsSensitiveRequest(request, path);
        var framedRoute = IsFrameProtectedRoute(path);
        var referrerPolicy = IsAuthRoute(path) ? "no-referrer" : IsAccountEmailPage(path) ? "same-origin" : "strict-origin-when-cross-origin";
        context.Response.OnStarting(() =>
        {
            ApplyHeaders(context.Response, sensitiveRequest, framedRoute, referrerPolicy);
            return Task.CompletedTask;
        });
        return next(context);
    }

    private void ApplyHeaders(HttpResponse response, bool sensitiveRequest, bool framedRoute, string referrerPolicy)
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

        if (config.PublicUrlIsHttps && !headers.ContainsKey("Strict-Transport-Security"))
        {
            headers.StrictTransportSecurity = HstsValue;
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

        if (!headers.ContainsKey("Cache-Control") && (sensitiveRequest || response.StatusCode >= StatusCodes.Status500InternalServerError))
        {
            headers.CacheControl = NoStore;
        }
    }

    private static bool IsSensitiveRequest(HttpRequest request, string path) =>
        request.Headers.ContainsKey("Authorization")
        || request.Cookies.ContainsKey(RequestAuth.SessionCookieName)
        || IsAuthRoute(path)
        || IsAccountEmailPage(path)
        || path.StartsWith("/billing/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/internal/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuthRoute(string path) =>
        path.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/oauth/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/auth", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/oauth", StringComparison.OrdinalIgnoreCase);

    private static bool IsAccountEmailPage(string path) =>
        string.Equals(path, "/forgot-password", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/reset-password", StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/verify-email", StringComparison.OrdinalIgnoreCase);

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

    private static async Task RejectAsync(HttpContext context, int statusCode, string code, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers.CacheControl = NoStore;
        await context.Response.WriteAsJsonAsync(
            new ApiError(code, message, context.TraceIdentifier),
            ServerJson.Options,
            context.RequestAborted);
    }
}

public static class SecurityRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleSecurity()
        {
            services.TryAddSingleton(SecurityConfig.FromEnvironment());
            services.AddSingleton<LocalRateLimiter>();
            services.AddSingleton<CookieCsrfMiddleware>();
            services.AddSingleton<HttpHardeningMiddleware>();
            services.AddSingleton<OAuthConsentTokens>();
            return services;
        }

        public IServiceCollection AddTerraScaleCors(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            if (config.AllowedOrigins.Count == 0)
            {
                return services;
            }

            services.AddCors(options => options.AddPolicy(HttpHardeningMiddleware.CorsPolicyName, policy => policy
                .WithOrigins([.. config.AllowedOrigins])
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(HttpHardeningMiddleware.ExposedHeaders)
                .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
            return services;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleHttpHardening(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            var hardening = app.Services.GetRequiredService<HttpHardeningMiddleware>();
            app.Use((context, next) => hardening.InvokeAsync(context, next));
            if (config.AllowedOrigins.Count > 0)
            {
                app.UseCors(HttpHardeningMiddleware.CorsPolicyName);
            }

            return app;
        }

        public WebApplication UseTerraScaleSecurity()
        {
            var limiter = app.Services.GetRequiredService<LocalRateLimiter>();
            var csrf = app.Services.GetRequiredService<CookieCsrfMiddleware>();
            app.Use((context, next) => limiter.InvokeAsync(context, next));
            app.Use((context, next) => csrf.InvokeAsync(context, next));
            return app;
        }
    }
}
