using Microsoft.AspNetCore.Http;
using TerraScale.Endpoints.Datastar;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;
using TerraScale.Ui.Runtime;

namespace TerraScale.Hosting;

public delegate ValueTask<bool> AppRouteCurrent(AppKey key, AppRequest request, CancellationToken cancellationToken);
public delegate ValueTask<AuthBranding> ResolveAuthBranding(string projectId, CancellationToken ct);

public sealed partial class AppWeb(
    AppService apps,
    AppChanges changes,
    AppIdentity identity,
    TimeProvider time,
    AppFiles files,
    AppPayments payments,
    AppAuth auth,
    ResolveAuthBranding? branding = null,
    AppRouteCurrent? routeCurrent = null)
{
    private const string PagePolicy = "default-src 'none'; script-src 'self' 'unsafe-eval'; style-src 'self'; font-src 'self'; media-src 'self'; connect-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
    private static readonly string BrowserPagePolicy = PagePolicy.Replace("script-src 'self'", "script-src 'self' blob:", StringComparison.Ordinal);

    public static bool IsAsset(HttpRequest request, DashboardAssets assets)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(assets);
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            return false;
        }

        var path = request.Path.Value;
        return path is "/apps.css" or "/apps-workspace.css" or "/apps.js" or "/fonts/Geist-Variable.woff2" or "/fonts/GeistMono-Variable.woff2" or "/vendor/datastar/datastar.js"
            || string.Equals(path, assets.Url(DashboardAssets.BrowserLight), StringComparison.Ordinal)
            || DashboardAssets.CoreStylesheets.Any(sheet => string.Equals(path, assets.Url(sheet), StringComparison.Ordinal));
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
            if (!await ProtocolAsync(context, key, token, ct))
            {
                await AccountAsync(context, key, token, ct);
            }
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
        if (AppRequestReader.ApiPath(input.Path.Value ?? "/") && input.Headers.TryGetValue("X-App-Version", out var header))
        {
            if (header.Count != 1 || !AppOrigins.IsValidVersion(header[0]))
            {
                await ErrorAsync(context, HostingError.Invalid("Supply one valid application version."));
                return;
            }
            expected = header[0];
        }
        if (live)
        {
            await WatchAsync(context, key, request, token, pageUrl, expected, view);
            return;
        }

        var datastar = input.Headers["Datastar-Request"] == "true";
        using var submission = request.Action.Length != 0 && view != Guid.Empty && datastar
            ? changes.BeginSubmission(view) : null;
        var result = await ExecuteAsync(key, request, token, expected, ct);
        if (result is HostingError { Code: StaleCode or DataCode } conflict)
        {
            context.Response.Headers[ConflictHeader] = conflict.Code == StaleCode ? "release" : "data";
        }
        await (result switch
        {
            AppExecution execution => SendAsync(context, key, execution, pageUrl, request.Action.Length != 0),
            HostingError { Code: StaleCode or DataCode } error when request.Action.Length != 0 && !datastar && AcceptsPage(input) =>
                ConflictPageAsync(context, error, pageUrl),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private const string StaleCode = "app_conflict";
    private const string DataCode = "app_data_conflict";
    private const string ConflictHeader = "X-App-Conflict";

    private static string? ExpectedVersion(HttpRequest input) =>
        input.Query["version"].LastOrDefault() is { } version && AppOrigins.IsValidVersion(version) ? version : null;

    private static string Language(HttpRequest input) =>
        input.Query["lang"].LastOrDefault() is { } lang && lang.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";

    private static bool AcceptsPage(HttpRequest input) =>
        input.Headers["Sec-Fetch-Mode"] == "navigate" || input.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal);

    private static bool Portuguese(HttpRequest input) =>
        input.Headers.AcceptLanguage.ToString().StartsWith("pt", StringComparison.OrdinalIgnoreCase) || Language(input) == "pt-BR";

    private static Task ConflictPageAsync(HttpContext context, HostingError error, string url)
    {
        var pt = Portuguese(context.Request);
        var data = error.Code == DataCode;
        var title = data
            ? pt ? "Estes dados mudaram" : "This data changed"
            : pt ? "Este app foi atualizado" : "This app was updated";
        var message = data
            ? pt
                ? "Outra alteração foi salva antes da sua, então nada foi salvo. Volte para copiar suas alterações, depois abra os dados mais recentes e tente de novo."
                : "Another change was saved before yours, so nothing was saved. Go back to copy your changes, then open the latest data and try again."
            : pt
                ? "Uma nova versão foi publicada antes do envio das suas alterações, então nada foi salvo. Volte para copiar suas alterações e depois abra a versão mais recente."
                : "A new version was published before your changes were sent, so nothing was saved. Go back to copy your changes, then open the latest version.";
        var link = data
            ? pt ? "Abrir os dados mais recentes" : "Open the latest data"
            : pt ? "Abrir a versão mais recente" : "Open the latest version";
        var page = new AppPage(
            title,
            [
                new AppNode("notice", message, Tone: "warning"),
                new AppNode("link", link, AppValidation.IsPageUrl(url) ? url : "/"),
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
        Results.Json(new { code = error.Code, message = PublicMessage(error), requestId = context.TraceIdentifier },
            HostingJson.Options, statusCode: error.Status).ExecuteAsync(context);

    private static string PublicMessage(HostingError error) => error switch
    {
        { Code: DataCode } => "The data changed before your change was saved. Reload it and try again.",
        { Code: "payment_pending" } => "Payment received. The application has not confirmed this receipt yet.",
        { Code: "checkout_expired" } => "This checkout session has expired. Start a new checkout to pay.",
        { Code: "checkout_denied" } => "Open the checkout from the application page.",
        { Code: "checkout_unavailable" } => "The payment provider is temporarily unavailable. Try again in a moment.",
        { Status: 400 } => "Check your request and try again.",
        { Status: 401 } => "Sign in to continue.",
        { Status: 403 } => "You don’t have permission to do this.",
        { Status: 404 } => "The requested item was not found.",
        { Status: 405 } => "That method is not allowed here.",
        { Status: 409 } => "The application changed. Refresh and try again.",
        { Status: 413 } => "Reduce the size of your upload or form.",
        { Status: 415 } => "Unsupported request format.",
        { Status: 429 } => "Too many requests. Try again later.",
        _ => "The application couldn’t complete your request.",
    };

    private const string BusyCode = "app_busy";
    private const int MaxBusyRetries = 8;
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(20);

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
            case AppWatchFrame { Error: { Code: not BusyCode } error }:
                await ErrorAsync(context, error);
                return;
            case var first:
                await DatastarResults.Stream((writer, ct) => StreamAsync(writer, watch, first, ct)).ExecuteAsync(context);
                return;
        }
    }

    internal static TimeSpan BusyDelay(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(15000d, 1000d * (1 << Math.Clamp(attempt - 1, 0, 4))) * (0.75 + Random.Shared.NextDouble() * 0.5));

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        await Task.Delay(delay, time, ct);
        return true;
    }

    private async ValueTask StreamAsync(DatastarWriter writer, AppWatch watch, AppWatchFrame first, CancellationToken ct)
    {
        if (!await watch.CurrentAsync(routeCurrent, ct))
        {
            return;
        }
        var busy = first.Error is null ? 0 : 1;
        if (busy == 0)
        {
            await watch.WriteAsync(writer, first, ct);
        }
        using var timer = new PeriodicTimer(Heartbeat, time);
        var heartbeat = timer.WaitForNextTickAsync(ct).AsTask();
        var next = Next();
        while (!ct.IsCancellationRequested)
        {
            var completed = await Task.WhenAny(heartbeat, next);
            if (completed == heartbeat)
            {
                if (!await heartbeat || !await watch.CurrentAsync(routeCurrent, ct))
                {
                    return;
                }
                await writer.HeartbeatAsync(ct);
                heartbeat = timer.WaitForNextTickAsync(ct).AsTask();
                continue;
            }
            if (!await next || watch.Subscription.IsComplete)
            {
                return;
            }
            if (!await watch.CurrentAsync(routeCurrent, ct))
            {
                return;
            }
            var frame = await watch.RefreshAsync(this, ct);
            if (!await watch.CurrentAsync(routeCurrent, ct))
            {
                return;
            }
            if (frame.Error is { Code: BusyCode })
            {
                if (++busy > MaxBusyRetries)
                {
                    return;
                }
                next = Next();
                continue;
            }
            if (frame.Error is not null)
            {
                return;
            }
            busy = 0;
            await watch.WriteAsync(writer, frame, ct);
            next = Next();
        }

        Task<bool> Next() => busy == 0
            ? watch.Subscription.WaitForChangeAsync(ct).AsTask()
            : DelayAsync(BusyDelay(busy), ct);
    }

    private sealed record AppWatchFrame(bool Stale, AppExecution? Content = null, HostingError? Error = null);

    private sealed class AppWatch(
        AppSubscription subscription, AppKey key, AppRequest request, string token, string url, string language, string? expected)
    {
        private bool? _shownStale;

        public AppSubscription Subscription => subscription;

        public ValueTask<bool> CurrentAsync(AppRouteCurrent? check, CancellationToken ct) => check is null ? ValueTask.FromResult(true) : check(key, request, ct);

        public async ValueTask<AppWatchFrame> RefreshAsync(AppWeb web, CancellationToken ct)
        {
            var reads = subscription.Reads;
            subscription.BeginRefresh();
            try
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
                    AppExecution { Reply.Page: { } page } execution => Adopt(execution, page, out reads),
                    AppExecution execution => Release(execution.Version),
                    HostingError { Code: StaleCode } => Stale(),
                    HostingError error => new AppWatchFrame(false, Error: error),
                };
            }
            finally
            {
                subscription.EndRefresh(reads);
            }
        }

        private AppWatchFrame Stale()
        {
            subscription.ReleaseOnly = true;
            return new AppWatchFrame(true);
        }

        private AppWatchFrame Adopt(AppExecution execution, AppPage page, out AppReadSet? reads)
        {
            expected ??= execution.Version;
            reads = execution.Reads;
            subscription.StateId = execution.StateId;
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
