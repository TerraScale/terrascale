using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Sentry;
using Sentry.AspNetCore;
using TerraScale.Endpoints;

namespace TerraScale.Server.Infrastructure;

public sealed record TelemetryConfig(string Dsn, string Environment, double TracesSampleRate, string Release)
{
    public const double DefaultTracesSampleRate = 0.2;

    public bool IsEnabled => Dsn.Length > 0;

    public static TelemetryConfig FromEnvironment() => new(
        ServerConfig.ReadSecret(["TS_SENTRY_DSN", "SENTRY_DSN"], ["TS_SENTRY_DSN_FILE", "SENTRY_DSN_FILE"]),
        Read("TS_SENTRY_ENVIRONMENT") is { Length: > 0 } environment ? environment
            : Read("ASPNETCORE_ENVIRONMENT") is { Length: > 0 } aspNetCore ? aspNetCore.ToLowerInvariant()
            : "production",
        double.TryParse(Read("TS_SENTRY_TRACES_SAMPLE_RATE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && rate is >= 0 and <= 1
            ? rate
            : DefaultTracesSampleRate,
        Read("TS_SENTRY_RELEASE") is { Length: > 0 } release ? release : AssemblyRelease());

    private static string Read(string name) => System.Environment.GetEnvironmentVariable(name)?.Trim() ?? string.Empty;

    private static string AssemblyRelease()
    {
        var assembly = typeof(TelemetryConfig).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";
        return $"terrascale@{version}";
    }
}

public static class TelemetryRegistration
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z' ";

    extension(WebApplicationBuilder builder)
    {
        public WebApplicationBuilder AddTerraScaleTelemetry(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            var telemetry = TelemetryConfig.FromEnvironment();
            var accessor = new HttpContextAccessor();
            var trustedProxies = TrustedProxies.FromEnvironment();
            builder.Services.AddSingleton(telemetry);
            builder.Services.AddSingleton(trustedProxies);
            builder.Services.AddSingleton<IHttpContextAccessor>(accessor);
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                trustedProxies.Apply(options);
            });
            ConfigureLogging(builder);
            if (telemetry.IsEnabled)
            {
                var scrubber = new SentryEventScrubber(accessor);
                builder.WebHost.UseSentry(options =>
                {
                    options.Dsn = telemetry.Dsn;
                    options.Environment = telemetry.Environment;
                    options.Release = telemetry.Release;
                    options.ServerName = config.Node;
                    options.SendDefaultPii = false;
                    options.EnableLogs = true;
                    options.MinimumBreadcrumbLevel = LogLevel.Information;
                    options.MinimumEventLevel = LogLevel.Error;
                    options.TracesSampleRate = telemetry.TracesSampleRate;
                    options.DiagnosticLevel = SentryLevel.Warning;
                    options.SetBeforeSend(scrubber.BeforeSend);
                    options.SetBeforeSendTransaction(scrubber.BeforeSendTransaction);
                    options.SetBeforeBreadcrumb(scrubber.BeforeBreadcrumb);
                    options.SetBeforeSendLog(SentryEventScrubber.BeforeSendLog);
                });
            }

            return builder;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleTelemetry(ServerConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            var timeProvider = app.Services.GetRequiredService<TimeProvider>();
            app.UseForwardedHeaders();
            app.UseTerraScaleRequestIdentity(() => Ulid.NewUlid(timeProvider.GetUtcNow()).ToString(), null);
            app.UseMiddleware<CrashBarrier>();
            app.Use(async (context, next) =>
            {
                SentrySdk.ConfigureScope(scope => ApplyScope(scope, context, config));
                await next(context);
            });
            return app;
        }
    }

    private static void ApplyScope(Scope scope, HttpContext context, ServerConfig config)
    {
        scope.SetTag("region", config.Region);
        scope.SetTag("node", config.Node);
        scope.SetTag("request_id", context.TraceIdentifier);
        if (RouteText(context, "projectId") is { } projectId)
        {
            scope.SetTag("project_id", projectId);
        }

        if (RouteText(context, "database") is { } database)
        {
            scope.SetTag("database", database);
        }

        scope.SetTag("endpoint", EndpointName(context));
    }

    private static string? RouteText(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } text ? text : null;

    private static string EndpointName(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } pattern })
        {
            return $"{context.Request.Method} /{pattern.TrimStart('/')}";
        }

        return endpoint?.DisplayName is { Length: > 0 } name ? name : $"{context.Request.Method} (unmatched)";
    }

    private static void ConfigureLogging(WebApplicationBuilder builder)
    {
        var logging = builder.Logging;
        logging.ClearProviders();
        if (builder.Environment.IsDevelopment())
        {
            logging.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.IncludeScopes = true;
                options.UseUtcTimestamp = true;
                options.TimestampFormat = TimestampFormat;
            });
        }
        else
        {
            logging.AddJsonConsole(options =>
            {
                options.IncludeScopes = true;
                options.UseUtcTimestamp = true;
                options.TimestampFormat = TimestampFormat.TrimEnd();
            });
        }

        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
    }
}
