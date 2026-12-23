using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Sentry;
using TerraScale.Engine.Storage;

namespace TerraScale.Server.Infrastructure;

public sealed record TelemetryConfig(string Dsn, string Environment, double TracesSampleRate, string Release)
{
    public const double DefaultTracesSampleRate = 0.0;

    public bool IsEnabled => Dsn.Length > 0;

    public static TelemetryConfig FromEnvironment() => new(
        ServerConfig.ReadSecret(["TS_SENTRY_DSN", "SENTRY_DSN"], ["TS_SENTRY_DSN_FILE", "SENTRY_DSN_FILE"], allowEmpty: true),
        Read("TS_SENTRY_ENVIRONMENT") is { Length: > 0 } environment ? environment
            : Read("ASPNETCORE_ENVIRONMENT") is { Length: > 0 } aspNetCore ? aspNetCore.ToLowerInvariant()
            : "production",
        double.TryParse(Read("TS_SENTRY_TRACES_SAMPLE_RATE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && rate is >= 0 and <= 1
            ? rate
            : DefaultTracesSampleRate,
        Read("TS_SENTRY_RELEASE") is { Length: > 0 } release ? release : AssemblyRelease());

    public static void ApplyScope(Scope scope, HttpContext context, ServerConfig? config)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(context);
        if (config is not null)
        {
            scope.SetTag("region", config.Region);
            scope.SetTag("node", config.Node);
        }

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

internal sealed class SentryShutdownService(IDisposable handle) : IHostedService, IDisposable
{
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private IDisposable? _handle = handle;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SentrySdk.FlushAsync(FlushTimeout);
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}

internal static class FastRequestId
{
    public static string NewString(long unixTimeMilliseconds) => FastUlid.NewRequestId(unixTimeMilliseconds);
}
