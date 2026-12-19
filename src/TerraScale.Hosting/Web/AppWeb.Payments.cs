using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    private const string WebhookPrefix = "/_pay/webhook/";

    private async Task PaymentAsync(HttpContext context, AppKey key, string token, CancellationToken ct)
    {
        var request = context.Request;
        var post = HttpMethods.IsPost(request.Method);
        var merchants = payments.Merchants(key);
        if (merchants.Count == 0)
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }
        if (request.ContentLength > HostingLimits.MaxRequestBytes)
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

        if (request.Path != "/_pay" || (post ? !AppRequestReader.AllowsPost(request, false) : !HttpMethods.IsGet(request.Method)))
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
        if (!AppValidation.IsPageUrl(page) || !RedirectHttpResult.IsLocalUrl(page)
            || !AppValidation.IsField(reference) || !AppOrigins.IsValidVersion(version)
            || separator >= 0 && !AppRequestReader.ReadQuery(page[separator..], fields))
        {
            await ErrorAsync(context, HostingError.Invalid("Use the checkout link on the application page."));
            return;
        }
        var path = PathString.FromUriComponent(separator < 0 ? page : page[..separator]);
        if (path.Value!.StartsWith("/_", StringComparison.Ordinal) || AppRequestReader.ApiPath(path.Value!))
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }
        await (await identity.ResolveAsync(key, token, ct) switch
        {
            AppUser { Id.Length: 0 } => ErrorAsync(context, new HostingError(401, "sign_in_required", "Sign in to check out.")),
            AppUser user => CheckoutAsync(context, key, WithOrigin(request, new AppRequest("GET", path.Value!, "", fields,
                new Dictionary<string, string>(StringComparer.Ordinal), "", user.Id)), page, reference, version, ct),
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
            if (AppValidation.IsField(id))
            {
                merchantId = id;
                return true;
            }
        }

        merchantId = null;
        return false;
    }

    private static IEnumerable<AppNode> Quotes(IReadOnlyList<AppNode> nodes, string reference)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == "checkout" && node.Name == reference)
            {
                yield return node;
            }
            if (node.Children is not null)
            {
                foreach (var quote in Quotes(node.Children, reference))
                {
                    yield return quote;
                }
            }
        }
    }

    private async Task CheckoutAsync(HttpContext context, AppKey key, AppRequest request,
        string url, string reference, string version, CancellationToken ct)
    {
        var result = await apps.ExecuteAsync(key, request, version, ct);
        await (result switch
        {
            AppExecution { Reply: { Status: 200, Page: { } page } }
                when Quotes(page.Children, reference).Take(2).ToArray() is [var quote] =>
                ReviewAsync(context, key, request, url, version, page, quote, ct),
            AppExecution => ErrorAsync(context, HostingError.Conflict()),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task ReviewAsync(HttpContext context, AppKey key, AppRequest request, string url,
        string version, AppPage page, AppNode quote, CancellationToken ct)
    {
        var amount = int.Parse(quote.Value!, CultureInfo.InvariantCulture);
        var currency = quote.Tone!;
        var reference = quote.Name!;
        var eligible = payments.MerchantsForCurrency(key, currency);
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
            if (origins.Length > 0)
            {
                context.Response.Headers.ContentSecurityPolicy =
                    $"default-src 'none'; style-src 'self'; font-src 'self'; frame-ancestors 'none'; form-action 'self' {string.Join(' ', origins)}; base-uri 'none'";
            }

            var options = eligible
                .Select(static merchant => new AppCheckoutOption(merchant.Id, merchant.Provider, merchant.Mode, merchant.Label, merchant.IsTest))
                .ToArray();
            await RazorResults.Page<AppCheckout>(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppCheckout.AppName)] = key.Name,
                [nameof(AppCheckout.Title)] = page.Title,
                [nameof(AppCheckout.Accent)] = page.Accent,
                [nameof(AppCheckout.Language)] = page.Language == "pt-BR" ? "pt-BR" : "en",
                [nameof(AppCheckout.PageUrl)] = url,
                [nameof(AppCheckout.Mount)] = Mount(context.Request),
                [nameof(AppCheckout.Version)] = version,
                [nameof(AppCheckout.Reference)] = reference,
                [nameof(AppCheckout.Amount)] = amount,
                [nameof(AppCheckout.Currency)] = currency,
                [nameof(AppCheckout.Mode)] = eligible[0].Mode,
                [nameof(AppCheckout.Options)] = options,
            }).ExecuteAsync(context);
            return;
        }

        var posted = new Dictionary<string, string>(StringComparer.Ordinal);
        var form = await AppRequestReader.ReadPostAsync(context.Request, posted, true, ct);
        await (form switch
        {
            string => StartCheckoutPostAsync(context, key, eligible, request, url, reference, currency, amount, posted, ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task StartCheckoutPostAsync(
        HttpContext context,
        AppKey key,
        IReadOnlyList<AppMerchant> eligible,
        AppRequest request,
        string url,
        string reference,
        string currency,
        int amount,
        Dictionary<string, string> posted,
        CancellationToken ct)
    {
        var requestedMerchant = posted.GetValueOrDefault("merchant");
        var merchant = requestedMerchant is { Length: > 0 }
            ? eligible.FirstOrDefault(item => string.Equals(item.Id, requestedMerchant, StringComparison.Ordinal))
            : eligible.Count == 1 ? eligible[0] : null;
        if (merchant is null
            || posted.GetValueOrDefault("amount") != amount.ToString(CultureInfo.InvariantCulture)
            || posted.GetValueOrDefault("currency") != currency
            || posted.GetValueOrDefault("mode") != merchant.Mode)
        {
            await ErrorAsync(context, HostingError.Conflict());
            return;
        }

        await (await payments.StartAsync(key, merchant, request.UserId, url, reference, currency, amount,
            new CheckoutReturn(request.Host, request.PathBase), ct) switch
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

        await (await AppRequestReader.ReadPostAsync(context.Request, fields, false, ct) switch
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
