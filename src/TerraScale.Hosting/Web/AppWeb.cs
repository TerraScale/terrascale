using Microsoft.AspNetCore.Http;
using TerraScale.Endpoints.Datastar;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Hosting;

public sealed partial class AppWeb(AppService apps, AppChanges changes, AppIdentity identity, TimeProvider time, AppFiles files,
    AppPayments payments, AppCatalog catalog, AppRegions regions, ForwardAppRequest? forward = null)
{
    private const int StreamBusyRetries = 5;

    public static bool IsAsset(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            && request.Path.Value is "/apps.css" or "/fonts/Geist-Variable.woff2" or "/vendor/datastar/datastar.js";
    }

    public static void ApplySecurityHeaders(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var headers = response.Headers;
        headers.CacheControl = "private, no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self' 'unsafe-eval'; style-src 'self'; font-src 'self'; media-src 'self'; connect-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
    }

    public async Task HandleAsync(HttpContext context, AppKey key)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(key);
        ApplySecurityHeaders(context.Response);
        regions.ApplyHeaders(context.Response, null);
        var input = context.Request;
        var ct = context.RequestAborted;
        var token = input.Cookies[CookieName(input)] ?? "";
        var writer = token.Length != 0 || !HttpMethods.IsGet(input.Method) && !HttpMethods.IsHead(input.Method)
            || input.Path.StartsWithSegments("/_auth") || input.Path.StartsWithSegments("/_pay") || input.Path.StartsWithSegments("/_files");
        await (await catalog.GetAsync(key, ct) switch
        {
            AppRecord record => RouteAsync(context, record, writer, token, ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task RouteAsync(HttpContext context, AppRecord record, bool writer, string token, CancellationToken ct)
    {
        regions.ApplyHeaders(context.Response, record.Placement);
        if (regions.Denied(record, writer) is HostingError denied)
        {
            if (denied.Code == AppRegions.WriterRequired && forward is not null)
            {
                await forward(context, record);
            }
            else
            {
                await ErrorAsync(context, denied);
            }
            return;
        }
        var key = record.Key;
        var input = context.Request;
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
            AppRequest parsed => DispatchAsync(context, key, parsed, token, ct),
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
        using var subscription = live ? changes.Subscribe(key, view) : null;
        if (live && subscription is null)
        {
            await ErrorAsync(context, HostingError.Busy());
            return;
        }

        var expected = request.Action.Length != 0 ? input.Query["version"].LastOrDefault() : null;
        using var submission = request.Action.Length != 0 && view != Guid.Empty && input.Headers["Datastar-Request"] == "true"
            ? changes.BeginSubmission(view) : null;
        var result = await ExecuteAsync(key, request, token, expected, ct);
        await (result switch
        {
            AppExecution { Reply.Page.Live: true } page when subscription is not null =>
                StreamAsync(context, subscription, page, pageUrl, key, request, token),
            AppExecution when live => ErrorAsync(context, HostingError.Missing()),
            AppExecution execution => SendAsync(context, execution, pageUrl, request.Action.Length != 0),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async ValueTask<AppExecutionResult> ExecuteAsync(
        AppKey key, AppRequest request, string token, string? expected, CancellationToken ct) =>
        await identity.ResolveAsync(key, token, ct) switch
        {
            AppUser user => await apps.ExecuteAsync(key, request with { UserId = user.Id }, expected, ct),
            HostingError error => error,
        };

    private static Task SendAsync(HttpContext context, AppExecution execution, string url, bool action)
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

        var parameters = Parameters(execution, url);
        if (action && context.Request.Headers["Datastar-Request"] == "true")
        {
            return DatastarResults.Patch<AppContent>(parameters, "#ts-content").ExecuteAsync(context);
        }
        return RazorResults.Page<AppPageView>(parameters, reply.Status).ExecuteAsync(context);
    }

    private static Dictionary<string, object?> Parameters(AppExecution execution, string url) =>
        new(StringComparer.Ordinal)
        {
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

    private Task StreamAsync(
        HttpContext context, AppSubscription subscription, AppExecution first, string url, AppKey key, AppRequest request, string token) =>
        DatastarResults.Stream(async (writer, ct) =>
        {
            subscription.StateId = first.StateId;
            subscription.DatabaseKey = first.DatabaseKey;
            await writer.PatchComponentAsync<AppContent>(Parameters(first, url), "#ts-content", cancellationToken: ct);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20), time);
            var heartbeat = timer.WaitForNextTickAsync(ct).AsTask();
            var changed = subscription.Reader.WaitToReadAsync(ct).AsTask();
            while (!ct.IsCancellationRequested)
            {
                var completed = await Task.WhenAny(heartbeat, changed);
                if (completed == heartbeat)
                {
                    if (!await heartbeat)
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
                var refreshed = await RefreshStreamAsync(subscription, key, request, token, ct);
                var page = refreshed switch
                {
                    AppExecution execution => execution,
                    HostingError => null,
                };
                if (page?.Reply.Page is null)
                {
                    return;
                }
                subscription.StateId = page.StateId;
                subscription.DatabaseKey = page.DatabaseKey;
                await writer.PatchComponentAsync<AppContent>(Parameters(page, url), "#ts-content", cancellationToken: ct);
                if (!page.Reply.Page.Live)
                {
                    return;
                }
                changed = subscription.Reader.WaitToReadAsync(ct).AsTask();
            }
        }).ExecuteAsync(context);

    private async ValueTask<AppExecutionResult> RefreshStreamAsync(
        AppSubscription subscription, AppKey key, AppRequest request, string token, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            subscription.Reader.TryRead(out _);
            var result = await ExecuteAsync(key, request, token, null, ct);
            if (result is not HostingError { Code: "app_busy" } || attempt >= StreamBusyRetries)
            {
                return result;
            }
            var baseMs = 25 << attempt;
            var delay = TimeSpan.FromMilliseconds(baseMs + Random.Shared.Next(baseMs));
            await Task.Delay(delay, time, ct);
        }
    }
}
