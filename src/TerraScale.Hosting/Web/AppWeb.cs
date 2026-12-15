using Microsoft.AspNetCore.Http;
using TerraScale.Endpoints.Datastar;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;
using TerraScale.Ui.Runtime;

namespace TerraScale.Hosting;

public delegate bool AppRouteCurrent(AppKey key, AppRequest request);
public delegate ValueTask<AuthBranding> ResolveAuthBranding(string projectId, CancellationToken ct);

public sealed partial class AppWeb(
    AppService apps,
    AppChanges changes,
    AppIdentity identity,
    TimeProvider time,
    AppFiles files,
    AppPayments payments,
    ResolveAuthBranding? branding = null,
    AppRouteCurrent? routeCurrent = null)
{
    private const string PagePolicy = "default-src 'none'; script-src 'self' 'unsafe-eval'; style-src 'self'; font-src 'self'; media-src 'self'; connect-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
    private static readonly string BrowserPagePolicy = PagePolicy.Replace("script-src 'self'", "script-src 'self' blob:", StringComparison.Ordinal);
    private static readonly string[] AuthStylesheets = ["tokens.css", "core.css", "app.css", "components.css"];

    public static bool IsAsset(HttpRequest request, DashboardAssets assets)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(assets);
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            return false;
        }

        var path = request.Path.Value;
        return path is "/apps.css" or "/apps.js" or "/fonts/Geist-Variable.woff2" or "/fonts/GeistMono-Variable.woff2" or "/vendor/datastar/datastar.js"
            || AuthStylesheets.Any(sheet => string.Equals(path, assets.Url(sheet), StringComparison.Ordinal));
    }

    private static AppRequest WithOrigin(HttpRequest input, AppRequest request) =>
        request with { Host = input.Host.Host.TrimEnd('.').ToLowerInvariant(), PathBase = input.PathBase.Value ?? "" };

    public async Task HandleAsync(HttpContext context, AppKey key)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(key);
        var headers = context.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.ContentSecurityPolicy = PagePolicy;
        var input = context.Request;
        var ct = context.RequestAborted;
        var token = input.Cookies[CookieName(input)] ?? "";
        if (input.Path.StartsWithSegments(AppAssets.Prefix, StringComparison.Ordinal) && await AssetAsync(context, key, ct))
        {
            return;
        }

        if (input.Path.StartsWithSegments("/_auth", StringComparison.Ordinal))
        {
            await AccountAsync(context, key, token, ct);
            return;
        }

        if (input.Path.StartsWithSegments("/_pay", StringComparison.Ordinal))
        {
            await PaymentAsync(context, key, token, ct);
            return;
        }

        if (input.Path == "/_files")
        {
            await FilesAsync(context, key, token, ct);
            return;
        }

        var request = await AppRequestReader.ReadAsync(input, ct);
        await (request switch
        {
            AppRequest parsed => DispatchAsync(context, key, WithOrigin(input, parsed), token, ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task DispatchAsync(HttpContext context, AppKey key, AppRequest request, string token, CancellationToken ct)
    {
        var input = context.Request;
        var live = input.Path == "/_events";
        var pageUrl = live || request.Action.Length != 0
            ? input.Query["page"].LastOrDefault() ?? "/"
            : input.Path.ToUriComponent() + input.QueryString;
        Guid.TryParseExact(input.Headers["X-App-View"], "N", out var view);
        var expected = live || request.Action.Length != 0 ? ExpectedVersion(input) : null;
        if (live)
        {
            await WatchAsync(context, key, request, token, pageUrl, expected, view);
            return;
        }

        var datastar = input.Headers["Datastar-Request"] == "true";
        using var submission = request.Action.Length != 0 && view != Guid.Empty && datastar
            ? changes.BeginSubmission(view) : null;
        var result = await ExecuteAsync(key, request, token, expected, ct);
        await (result switch
        {
            AppExecution execution => SendAsync(context, key, execution, pageUrl, request.Action.Length != 0),
            HostingError { Code: StaleCode } error when request.Action.Length != 0 && !datastar && AcceptsPage(input) =>
                StalePageAsync(context, error, pageUrl),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private const string StaleCode = "app_conflict";

    private static string? ExpectedVersion(HttpRequest input) =>
        input.Query["version"].LastOrDefault() is { } version && AppOrigins.IsValidVersion(version) ? version : null;

    private static string Language(HttpRequest input) =>
        input.Query["lang"].LastOrDefault() is { } lang && lang.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";

    private static bool AcceptsPage(HttpRequest input) =>
        input.Headers["Sec-Fetch-Mode"] == "navigate" || input.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal);

    private static Task StalePageAsync(HttpContext context, HostingError error, string url)
    {
        var pt = context.Request.Headers.AcceptLanguage.ToString().StartsWith("pt", StringComparison.OrdinalIgnoreCase);
        var page = new AppPage(
            pt ? "Este app foi atualizado" : "This app was updated",
            [
                new AppNode("notice", pt
                    ? "Uma nova versão foi publicada antes do envio das suas alterações, então nada foi salvo. Volte para copiar suas alterações e depois abra a versão mais recente."
                    : "A new version was published before your changes were sent, so nothing was saved. Go back to copy your changes, then open the latest version.",
                    Tone: "warning"),
                new AppNode("link", pt ? "Abrir a versão mais recente" : "Open the latest version",
                    AppValidation.IsPageUrl(url) ? url : "/"),
            ],
            Language: pt ? "pt-BR" : "en",
            Live: false);
        return RazorResults.Page<AppPageView>(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [nameof(AppPageView.Page)] = page,
            [nameof(AppPageView.PageUrl)] = url,
            [nameof(AppPageView.Version)] = string.Empty,
            [nameof(AppPageView.Mount)] = context.Request.PathBase.Value ?? "",
        }, error.Status).ExecuteAsync(context);
    }

    private ValueTask<HostedAppResult> ReleaseAsync(AppKey key, CancellationToken ct) => apps.GetAsync(key, ct);

    private async ValueTask<AppExecutionResult> ExecuteAsync(
        AppKey key, AppRequest request, string token, string? expected, CancellationToken ct) =>
        await identity.ResolveAsync(key, token, ct) switch
        {
            AppUser user => await apps.ExecuteAsync(key, request with { UserId = user.Id }, expected, ct),
            HostingError error => error,
        };

    private Task SendAsync(HttpContext context, AppKey key, AppExecution execution, string url, bool action)
    {
        var reply = execution.Reply;
        context.Response.Headers["X-App-Version"] = execution.Version;
        if (execution.File is { } file)
        {
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return reply.Attachment is { Play: true }
                ? Results.File(file.Bytes, AppFiles.MediaType(file.Name), enableRangeProcessing: true).ExecuteAsync(context)
                : Results.File(file.Bytes, "application/octet-stream", file.Name).ExecuteAsync(context);
        }
        if (reply.Filename is { } name)
        {
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            var type = Path.GetExtension(name) switch
            {
                ".csv" => "text/csv",
                ".tsv" => "text/tab-separated-values",
                ".ics" => "text/calendar",
                ".json" => "application/json",
                _ => "text/plain",
            };
            return Results.File(System.Text.Encoding.UTF8.GetBytes(reply.Body!), type + "; charset=utf-8", name).ExecuteAsync(context);
        }
        if (reply.Page is null)
        {
            return Results.Text(reply.Body, reply.Format == "json" ? "application/json; charset=utf-8" : "text/plain; charset=utf-8",
                statusCode: reply.Status).ExecuteAsync(context);
        }

        if (!action && reply.Status == 401 && HttpMethods.IsGet(context.Request.Method)
            && context.Request.Headers["Sec-Fetch-Mode"] == "navigate" && AppValidation.IsPageUrl(url))
        {
            var language = reply.Page.Language == "pt-BR" ? "&lang=pt-BR" : "";
            return ReturnAsync(context, $"/_auth/login?page={Uri.EscapeDataString(url)}{language}");
        }

        var parameters = Parameters(execution, url, context.Request.PathBase.Value ?? "");
        if (action && context.Request.Headers["Datastar-Request"] == "true")
        {
            return DatastarResults.Patch<AppContent>(parameters, "#ts-content").ExecuteAsync(context);
        }
        return PageAsync(context, key, execution, parameters);
    }

    private static Dictionary<string, object?> Parameters(AppExecution execution, string url, string mount) =>
        new(StringComparer.Ordinal)
        {
            [nameof(AppContent.Mount)] = mount,
            [nameof(AppContent.Page)] = execution.Reply.Page,
            [nameof(AppContent.PageUrl)] = url,
            [nameof(AppContent.Version)] = execution.Version,
        };

    private static Task ErrorAsync(HttpContext context, HostingError error) =>
        Results.Json(new { code = error.Code, message = PublicMessage(error.Status), requestId = context.TraceIdentifier },
            HostingJson.Options, statusCode: error.Status).ExecuteAsync(context);

    private static string PublicMessage(int status) => status switch
    {
        400 => "Check your request and try again.",
        401 => "Sign in to continue.",
        403 => "You don’t have permission to do this.",
        404 => "The requested item was not found.",
        409 => "The application changed. Refresh and try again.",
        413 => "Reduce the size of your upload or form.",
        429 => "Too many requests. Try again later.",
        _ => "The application couldn’t complete your request.",
    };

    private async Task WatchAsync(
        HttpContext context, AppKey key, AppRequest request, string token, string url, string? expected, Guid view)
    {
        var release = context.Request.Query["watch"].LastOrDefault() == "release";
        using var subscription = changes.Subscribe(key, view);
        if (subscription is null)
        {
            await ErrorAsync(context, HostingError.Busy());
            return;
        }

        subscription.ReleaseOnly = release;
        var watch = new AppWatch(subscription, key, request, token, url, Language(context.Request), expected);
        switch (await watch.RefreshAsync(this, context.RequestAborted))
        {
            case AppWatchFrame { Error: { } error }:
                await ErrorAsync(context, error);
                return;
            case var first:
                await DatastarResults.Stream((writer, ct) => StreamAsync(writer, watch, first, ct)).ExecuteAsync(context);
                return;
        }
    }

    private async ValueTask StreamAsync(DatastarWriter writer, AppWatch watch, AppWatchFrame first, CancellationToken ct)
    {
        if (!watch.Current(routeCurrent))
        {
            return;
        }
        await watch.WriteAsync(writer, first, ct);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20), time);
        var heartbeat = timer.WaitForNextTickAsync(ct).AsTask();
        var changed = watch.Subscription.Reader.WaitToReadAsync(ct).AsTask();
        while (!ct.IsCancellationRequested)
        {
            var completed = await Task.WhenAny(heartbeat, changed);
            if (completed == heartbeat)
            {
                if (!await heartbeat || !watch.Current(routeCurrent))
                {
                    return;
                }
                await writer.HeartbeatAsync(ct);
                heartbeat = timer.WaitForNextTickAsync(ct).AsTask();
                continue;
            }
            if (!await changed)
            {
                return;
            }
            watch.Subscription.Reader.TryRead(out _);
            var frame = await watch.RefreshAsync(this, ct);
            if (frame.Error is not null || !watch.Current(routeCurrent))
            {
                return;
            }
            await watch.WriteAsync(writer, frame, ct);
            changed = watch.Subscription.Reader.WaitToReadAsync(ct).AsTask();
        }
    }

    private sealed record AppWatchFrame(bool Stale, AppExecution? Content = null, HostingError? Error = null);

    private sealed class AppWatch(
        AppSubscription subscription, AppKey key, AppRequest request, string token, string url, string language, string? expected)
    {
        private bool? _shownStale;

        public AppSubscription Subscription => subscription;

        public bool Current(AppRouteCurrent? check) => check is null || check(key, request);

        public async ValueTask<AppWatchFrame> RefreshAsync(AppWeb web, CancellationToken ct)
        {
            if (subscription.ReleaseOnly)
            {
                return await web.ReleaseAsync(key, ct) switch
                {
                    HostedAppInfo info => Compare(info.Version),
                    HostingError error => new AppWatchFrame(false, Error: error),
                };
            }

            return await web.ExecuteAsync(key, request, token, expected, ct) switch
            {
                AppExecution { Reply.Page: { } page } execution => Adopt(execution, page),
                AppExecution execution => Release(execution.Version),
                HostingError { Code: StaleCode } => new AppWatchFrame(true),
                HostingError error => new AppWatchFrame(false, Error: error),
            };
        }

        private AppWatchFrame Adopt(AppExecution execution, AppPage page)
        {
            expected ??= execution.Version;
            subscription.StateId = execution.StateId;
            subscription.DatabaseKey = execution.DatabaseKey;
            subscription.ReleaseOnly = !page.Live;
            return new AppWatchFrame(false, execution);
        }

        private AppWatchFrame Release(string version)
        {
            subscription.ReleaseOnly = true;
            return Compare(version);
        }

        private AppWatchFrame Compare(string version)
        {
            expected ??= version;
            return new AppWatchFrame(!string.Equals(expected, version, StringComparison.Ordinal));
        }

        public async ValueTask WriteAsync(DatastarWriter writer, AppWatchFrame frame, CancellationToken ct)
        {
            if (frame.Content is { } content)
            {
                await writer.PatchComponentAsync<AppContent>(Parameters(content, url, request.PathBase), "#ts-content", cancellationToken: ct);
            }
            if (_shownStale != frame.Stale)
            {
                _shownStale = frame.Stale;
                await writer.PatchComponentAsync<AppReleaseNotice>(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [nameof(AppReleaseNotice.Stale)] = frame.Stale,
                    [nameof(AppReleaseNotice.Mount)] = request.PathBase,
                    [nameof(AppReleaseNotice.Language)] = language,
                    [nameof(AppReleaseNotice.PageUrl)] = url,
                }, "#ts-release", cancellationToken: ct);
            }
        }
    }
}
