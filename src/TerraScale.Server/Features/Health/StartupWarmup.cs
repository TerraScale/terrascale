using System.Globalization;

namespace TerraScale.Server.Features.Health;

public sealed partial class StartupWarmup(
    IHttpClientFactory httpClientFactory,
    ServerConfig config,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<StartupWarmup> logger) : BackgroundService
{
    public static readonly IReadOnlyList<string> Routes =
    [
        "/openapi/terrascale.json",
        "/",
        "/login",
        "/register",
        "/docs",
        "/docs/quickstart",
        "/api/docs/terrascale",
        "/terms",
        "/privacy",
        "/security",
    ];

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private volatile bool _complete;

    public bool Complete => _complete || config.LocalServer is not null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Complete)
        {
            return;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        {
            await started.Task.WaitAsync(stoppingToken);
        }

        var origin = new Uri($"http://127.0.0.1:{config.Port.ToString(CultureInfo.InvariantCulture)}");
        using var client = httpClientFactory.CreateClient();
        var startedAt = timeProvider.GetTimestamp();
        await Parallel.ForEachAsync(
            Routes,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken },
            async (route, token) => await WarmAsync(client, new Uri(origin, route), route, token));

        var elapsedMs = (long)timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
        _complete = true;
        LogWarmed(logger, Routes.Count, elapsedMs);
    }

    private async Task WarmAsync(HttpClient client, Uri uri, string route, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseContentRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogRouteFailed(logger, route, $"HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}");
            }
        }
        catch (HttpRequestException ex)
        {
            LogRouteFailed(logger, route, ex.Message);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            LogRouteFailed(logger, route, $"no response within {RequestTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
        }
    }

    [LoggerMessage(EventId = 7902, Level = LogLevel.Information, Message = "Startup warm-up rendered {Routes} routes in {ElapsedMs} ms; readiness is open")]
    private static partial void LogWarmed(ILogger logger, int routes, long elapsedMs);

    [LoggerMessage(EventId = 7903, Level = LogLevel.Warning, Message = "Startup warm-up of {Route} failed: {Reason}")]
    private static partial void LogRouteFailed(ILogger logger, string route, string reason);
}
