using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;
using TerraScale.Ui.Runtime;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    private const string WebhookPrefix = "/_pay/webhook/";

    private Task PaymentAsync(HttpContext context, AppKey key, string token, CancellationToken ct) =>
        PaymentAsync(context, key, key, token, null, ct);

    internal Task PaymentAsync(HttpContext context, AppKey key, string token, AppTenant? tenant, CancellationToken ct) =>
        PaymentAsync(context, key, key, token, tenant, ct);

    private async Task PaymentAsync(HttpContext context, AppKey key, AppKey authKey, string token, AppTenant? tenant, CancellationToken ct)
    {
        var request = context.Request;
        var post = HttpMethods.IsPost(request.Method);
        var merchants = payments.Merchants(key);
        if (merchants.Count == 0)
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }
        if (request.ContentLength > AppUrlRules.MaxRequestBytes)
        {
            await ErrorAsync(context, new HostingError(413, "request_too_large", "Payment request too large."));
            return;
        }
        if (post && TryParseWebhookPath(request.Path.Value, out var webhookMerchantId))
        {
            if (payments.Merchant(key, webhookMerchantId) is not { } webhookMerchant)
            {
                await ErrorAsync(context, HostingError.Missing());
                return;
            }
            await WebhookAsync(context, key, webhookMerchant, ct);
            return;
        }

        if (request.Path != "/_pay" || (post ? !AppUrlRules.AllowsPost(request, false) : !HttpMethods.IsGet(request.Method)))
        {
            await ErrorAsync(context, new HostingError(403, "checkout_denied", "Open the checkout in this application."));
            return;
        }

        var query = request.Query;
        var page = query["page"].ToString();
        var reference = query["ref"].ToString();
        var version = query["version"].ToString();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var separator = page.IndexOf('?');
        if (!AppUrlRules.IsPageUrl(page) || !RedirectHttpResult.IsLocalUrl(page)
            || !AppUrlRules.IsField(reference) || !AppOrigins.IsValidVersion(version)
            || separator >= 0 && !AppUrlRules.ReadQuery(page[separator..], fields))
        {
            await ErrorAsync(context, HostingError.Invalid("Use the checkout link on the application page."));
            return;
        }
        var path = PathString.FromUriComponent(separator < 0 ? page : page[..separator]);
        if (path.Value!.StartsWith("/_", StringComparison.Ordinal) || AppUrlRules.ApiPath(path.Value!))
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }
        await (await identity.ResolveAsync(authKey, token, ct) switch
        {
            AppUser { Id.Length: 0 } => ErrorAsync(context, new HostingError(401, "sign_in_required", "Sign in to check out.")),
            AppUser user => CheckoutAsync(context, key, authKey, new AppCaller(user.Id, user.Email), tenant, page, reference, version, ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private static bool TryParseWebhookPath(string? path, out string? merchantId)
    {
        if (string.Equals(path, "/_pay/webhook", StringComparison.Ordinal))
        {
            merchantId = null;
            return true;
        }

        if (path is { Length: > 0 } value && value.StartsWith(WebhookPrefix, StringComparison.Ordinal))
        {
            var id = value[WebhookPrefix.Length..];
            if (AppUrlRules.IsField(id))
            {
                merchantId = id;
                return true;
            }
        }

        merchantId = null;
        return false;
    }

    private async Task CheckoutAsync(HttpContext context, AppKey key, AppKey authKey, AppCaller user, AppTenant? tenant,
        string url, string reference, string version, CancellationToken ct)
    {
        var result = await payments.QuoteAsync(key, user, tenant, url, reference, ct);
        await (result switch
        {
            PaymentQuote quote => ReviewAsync(context, key, authKey, tenant, user, url, version, quote, ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task ReviewAsync(HttpContext context, AppKey key, AppKey authKey, AppTenant? tenant, AppCaller user, string url,
        string version, PaymentQuote quote, CancellationToken ct)
    {
        var eligible = payments.MerchantsForCurrency(key, quote.Currency);
        if (eligible.Count == 0)
        {
            await ErrorAsync(context, HostingError.Invalid("No configured payment method supports this currency."));
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method))
        {
            var origins = eligible
                .SelectMany(static merchant => merchant.FormActionOrigins())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var formAction = origins.Length > 0 ? $"'self' {string.Join(' ', origins)}" : "'self'";
            context.Response.Headers.ContentSecurityPolicy =
                $"default-src 'none'; style-src 'self'; font-src 'self'; img-src 'self' https:; frame-ancestors 'none'; form-action {formAction}; base-uri 'none'";

            var brand = branding is null ? AuthBranding.Customer : await branding(key.ProjectId, ct);
            var options = eligible
                .Select(static merchant => new AppCheckoutOption(merchant.Id, merchant.Provider, merchant.Mode, merchant.Label, merchant.IsTest))
                .ToArray();
            await RazorResults.Page<AppCheckout>(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppCheckout.AppName)] = key.Name,
                [nameof(AppCheckout.Title)] = quote.Title,
                [nameof(AppCheckout.Branding)] = brand,
                [nameof(AppCheckout.Language)] = quote.Language,
                [nameof(AppCheckout.PageUrl)] = url,
                [nameof(AppCheckout.Mount)] = Mount(context.Request),
                [nameof(AppCheckout.Version)] = version,
                [nameof(AppCheckout.Reference)] = quote.Reference,
                [nameof(AppCheckout.Amount)] = quote.Amount,
                [nameof(AppCheckout.Currency)] = quote.Currency,
                [nameof(AppCheckout.Mode)] = eligible[0].Mode,
                [nameof(AppCheckout.Options)] = options,
            }).ExecuteAsync(context);
            return;
        }

        var posted = new Dictionary<string, string>(StringComparer.Ordinal);
        var form = await AppUrlRules.ReadPostAsync(context.Request, posted, true, ct);
        await (form switch
        {
            string => StartCheckoutPostAsync(context, key, authKey, tenant, eligible, user, url, quote, posted, ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task StartCheckoutPostAsync(
        HttpContext context,
        AppKey key,
        AppKey authKey,
        AppTenant? tenant,
        IReadOnlyList<AppMerchant> eligible,
        AppCaller user,
        string url,
        PaymentQuote quote,
        Dictionary<string, string> posted,
        CancellationToken ct)
    {
        var requestedMerchant = posted.GetValueOrDefault("merchant");
        var merchant = requestedMerchant is { Length: > 0 }
            ? eligible.FirstOrDefault(item => string.Equals(item.Id, requestedMerchant, StringComparison.Ordinal))
            : eligible.Count == 1 ? eligible[0] : null;
        if (merchant is null
            || posted.GetValueOrDefault("amount") != quote.Amount.ToString(CultureInfo.InvariantCulture)
            || posted.GetValueOrDefault("currency") != quote.Currency
            || posted.GetValueOrDefault("mode") != merchant.Mode)
        {
            await ErrorAsync(context, HostingError.Conflict());
            return;
        }

        var host = context.Request.Host.Host.TrimEnd('.').ToLowerInvariant();
        var pathBase = context.Request.PathBase.Value ?? "";
        await (await payments.StartAsync(key, authKey, tenant, merchant, user.Id, url, quote.Reference, quote.Currency, quote.Amount,
            new CheckoutReturn(host, pathBase), ct) switch
        {
            CheckoutRedirect target => ReturnAsync(context, target.Location),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task WebhookAsync(HttpContext context, AppKey key, AppMerchant merchant, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in context.Request.Headers)
        {
            headers[header.Key] = header.Value.ToString();
        }

        if (context.Items.TryGetValue(RequestIdentity.OriginalHeaderItemKey, out var originalRequestId)
            && originalRequestId is string rawRequestId)
        {
            headers[RequestIdentity.Header] = rawRequestId;
        }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in context.Request.Query)
        {
            query[pair.Key] = pair.Value.ToString();
        }

        await (await AppUrlRules.ReadPostAsync(context.Request, fields, false, ct) switch
        {
            string raw => await payments.ReceiveAsync(key, merchant, new PaymentWebhookRequest(raw, headers, query), ct) switch
            {
                HostingSuccess => Results.NoContent().ExecuteAsync(context),
                HostingError error => ErrorAsync(context, error),
            },
            HostingError error => ErrorAsync(context, error),
        });
    }
}
