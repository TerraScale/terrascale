using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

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

    private const string UnknownKey = "ts_key_startup_warmup";

    private static readonly IReadOnlyList<(HttpMethod Method, string Route)> RefusedRoutes =
    [
        (HttpMethod.Get, "/databases/warmup/collections/items/documents/one"),
        (HttpMethod.Post, "/databases/warmup/collections/items/query"),
        (HttpMethod.Put, "/databases/warmup/collections/items/documents/one"),
        (HttpMethod.Post, "/databases/warmup/transactions"),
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

        var databaseStartedAt = timeProvider.GetTimestamp();
        foreach (var (method, route) in RefusedRoutes)
        {
            await WarmRefusedAsync(client, method, new Uri(origin, route), route, stoppingToken);
        }

        if (await DatabaseWarmup.RunAsync(timeProvider, stoppingToken) is DatabaseWarmupFailed failed)
        {
            LogRouteFailed(logger, "the database engine", failed.Reason);
        }

        var elapsedMs = (long)timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
        var databaseMs = (long)timeProvider.GetElapsedTime(databaseStartedAt).TotalMilliseconds;
        _complete = true;
        LogWarmed(logger, Routes.Count, elapsedMs, databaseMs);
    }

    private Task WarmAsync(HttpClient client, Uri uri, string route, CancellationToken stoppingToken) =>
        SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get, uri), static status => (int)status is >= 200 and <= 299, route, stoppingToken);

    private Task WarmRefusedAsync(HttpClient client, HttpMethod method, Uri uri, string route, CancellationToken stoppingToken) =>
        SendAsync(
            client,
            () =>
            {
                var request = new HttpRequestMessage(method, uri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", UnknownKey);
                if (method != HttpMethod.Get)
                {
                    request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                }

                return request;
            },
            static status => status == HttpStatusCode.Unauthorized,
            route,
            stoppingToken);

    private async Task SendAsync(HttpClient client, Func<HttpRequestMessage> create, Func<HttpStatusCode, bool> expected, string route, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var request = create();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            if (!expected(response.StatusCode))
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

    [LoggerMessage(EventId = 7902, Level = LogLevel.Information, Message = "Startup warm-up rendered {Routes} routes and exercised the database API in {ElapsedMs} ms, {DatabaseMs} ms of it for the database API; readiness is open")]
    private static partial void LogWarmed(ILogger logger, int routes, long elapsedMs, long databaseMs);

    [LoggerMessage(EventId = 7903, Level = LogLevel.Warning, Message = "Startup warm-up of {Route} failed: {Reason}")]
    private static partial void LogRouteFailed(ILogger logger, string route, string reason);
}
