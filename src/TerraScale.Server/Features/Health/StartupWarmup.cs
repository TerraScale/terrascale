using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public sealed partial class StartupWarmup(
    IHttpClientFactory httpClientFactory,
    ServerConfig config,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    SystemStore systemStore,
    AuthStore authStore,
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

    private const string GatedRoute = "/app/apps";

    private static readonly IReadOnlyList<string> ConsoleRoutes =
    [
        "/app/overview",
        "/app/databases",
        "/app/queues",
        GatedRoute,
        "/app/metrics",
        "/app/keys",
        "/app/projects",
    ];

    private static readonly TimeSpan ConsoleSessionLifetime = TimeSpan.FromMinutes(1);

    private const int ConsolePasses = 2;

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

        var consoleStartedAt = timeProvider.GetTimestamp();
        await WarmConsoleAsync(client, origin, stoppingToken);
        var consoleMs = (long)timeProvider.GetElapsedTime(consoleStartedAt).TotalMilliseconds;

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
        LogWarmed(logger, Routes.Count, elapsedMs, databaseMs, consoleMs);
    }

    private async Task WarmConsoleAsync(HttpClient client, Uri origin, CancellationToken stoppingToken)
    {
        var user = new UserInfo("warmup-" + Guid.NewGuid().ToString("N"), "warmup@invalid", "Warm-up", timeProvider.GetUtcNow(), EmailVerified: true);
        authStore.WarmupUser = user;
        var project = new ProjectInfo(FastUlid.NewRequestId(user.CreatedAt.ToUnixTimeMilliseconds()), "warmup", user.Id, user.CreatedAt, "owner");
        var token = systemStore.BeginWarmup(user, project, ConsoleSessionLifetime);
        try
        {
            for (var pass = 0; pass < ConsolePasses; pass++)
            {
                foreach (var route in ConsoleRoutes)
                {
                    await SendAsync(
                        client,
                        () =>
                        {
                            var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"{route}?projectId={project.Id}"));
                            request.Headers.Add("Cookie", $"{RequestAuth.SessionCookieName}={token}");
                            return request;
                        },
                        status => (int)status is >= 200 and <= 299 || (status == HttpStatusCode.NotFound && route == GatedRoute),
                        route,
                        stoppingToken);
                }
            }
        }
        finally
        {
            authStore.WarmupUser = null;
            systemStore.EndWarmup();
        }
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

    [LoggerMessage(EventId = 7902, Level = LogLevel.Information, Message = "Startup warm-up rendered {Routes} routes and exercised the database API in {ElapsedMs} ms, {DatabaseMs} ms of it for the database API and {ConsoleMs} ms for signed-in console pages; readiness is open")]
    private static partial void LogWarmed(ILogger logger, int routes, long elapsedMs, long databaseMs, long consoleMs);

    [LoggerMessage(EventId = 7903, Level = LogLevel.Warning, Message = "Startup warm-up of {Route} failed: {Reason}")]
    private static partial void LogRouteFailed(ILogger logger, string route, string reason);
}
