using Microsoft.AspNetCore.Http;
using TerraScale.Ui.Runtime;

namespace TerraScale.Hosting;

public delegate ValueTask<bool> AppMembershipCheck(AppKey key, string userId, string tenantId, CancellationToken cancellationToken);

public delegate ValueTask<AuthBranding> ResolveAuthBranding(string projectId, CancellationToken ct);

public sealed partial class AppWeb(
    AppIdentity identity,
    AppPayments payments,
    AppAuth auth,
    AppReleaseCache releases,
    ResolveAuthBranding? branding = null,
    AppMembershipCheck? membership = null,
    TerraScaleSignIn? platformSignIn = null)
{
    private const string PagePolicy = "default-src 'none'; style-src 'self'; font-src 'self'; img-src 'self' https:; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
    private const string DataCode = "app_data_conflict";

    public static bool IsAsset(HttpRequest request, DashboardAssets assets)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(assets);
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            return false;
        }

        var path = request.Path.Value;
        return path is "/fonts/Geist-Variable.woff2" or "/fonts/GeistMono-Variable.woff2"
            || string.Equals(path, assets.Url(DashboardAssets.BrowserLight), StringComparison.Ordinal)
            || DashboardAssets.CoreStylesheets.Any(sheet => string.Equals(path, assets.Url(sheet), StringComparison.Ordinal));
    }

    public Task HandleAsync(HttpContext context, AppKey key) =>
        HandleHostRouteAsync(context, key, key, null, context.RequestAborted);

    public async Task HandleHostRouteAsync(
        HttpContext context, AppKey authKey, AppKey appKey, AppTenant? tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authKey);
        ArgumentNullException.ThrowIfNull(appKey);
        var headers = context.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.ContentSecurityPolicy = PagePolicy;
        var input = context.Request;
        var token = input.Cookies[CookieName(input)] ?? "";

        if (tenant is not null && token.Length > 0
            && (await identity.ResolveAsync(authKey, token, ct) is not AppUser { Id.Length: > 0 } user
                || membership is null || !await membership(authKey, user.Id, tenant.Id, ct)))
        {
            token = "";
        }

        if (input.Path.Value is "/_auth/terrascale" or "/_auth/terrascale/callback")
        {
            await TerraScaleAsync(context, authKey, appKey, tenant, ct);
            return;
        }

        if (input.Path.StartsWithSegments("/_auth", StringComparison.Ordinal))
        {
            if (!await ProtocolAsync(context, authKey, token, ct))
            {
                await AccountAsync(context, authKey, token, tenant, ct);
            }
            return;
        }

        if (input.Path.StartsWithSegments("/_pay", StringComparison.Ordinal))
        {
            await PaymentAsync(context, appKey, authKey, token, tenant, ct);
            return;
        }

        await ErrorAsync(context, HostingError.Missing());
    }

    private static string Language(HttpRequest input) =>
        input.Query["lang"].LastOrDefault() is { } lang && lang.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";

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
}
