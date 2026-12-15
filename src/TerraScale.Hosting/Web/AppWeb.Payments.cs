using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    private async Task PaymentAsync(HttpContext context, AppKey key, string token, CancellationToken ct)
    {
        var request = context.Request;
        var post = HttpMethods.IsPost(request.Method);
        if (payments.Merchant(key) is not { } merchant)
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }
        if (request.ContentLength > HostingLimits.MaxRequestBytes)
        {
            await ErrorAsync(context, new HostingError(413, "request_too_large", "Payment request too large."));
            return;
        }
        if (post && request.Path == "/_pay/webhook")
        {
            await WebhookAsync(context, key, merchant, ct);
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
        if (path.Value!.StartsWith("/_", StringComparison.Ordinal) || path.StartsWithSegments("/api"))
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }
        await (await identity.ResolveAsync(key, token, ct) switch
        {
            AppUser { Id.Length: 0 } => ErrorAsync(context, new HostingError(401, "sign_in_required", "Sign in to check out.")),
            AppUser user => CheckoutAsync(context, key, merchant, WithOrigin(request, new AppRequest("GET", path.Value!, "", fields,
                new Dictionary<string, string>(StringComparer.Ordinal), "", user.Id)), page, reference, version, ct),
            HostingError error => ErrorAsync(context, error),
        });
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

    private async Task CheckoutAsync(HttpContext context, AppKey key, AppMerchant merchant, AppRequest request,
        string url, string reference, string version, CancellationToken ct)
    {
        var result = await apps.ExecuteAsync(key, request, version, ct);
        await (result switch
        {
            AppExecution { Reply: { Status: 200, Page: { } page } }
                when Quotes(page.Children, reference).Take(2).ToArray() is [var quote] =>
                ReviewAsync(context, key, merchant, request, url, version, page, quote, ct),
            AppExecution => ErrorAsync(context, HostingError.Conflict()),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task ReviewAsync(HttpContext context, AppKey key, AppMerchant merchant, AppRequest request, string url,
        string version, AppPage page, AppNode quote, CancellationToken ct)
    {
        var amount = int.Parse(quote.Value!, CultureInfo.InvariantCulture);
        var currency = quote.Tone!;
        var reference = quote.Name!;
        if (HttpMethods.IsGet(context.Request.Method))
        {
            if (merchant.Mode != "local")
            {
                context.Response.Headers.ContentSecurityPolicy =
                    "default-src 'none'; style-src 'self'; font-src 'self'; frame-ancestors 'none'; form-action 'self' https://checkout.stripe.com; base-uri 'none'";
            }
            await RazorResults.Page<AppCheckout>(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppCheckout.AppName)] = key.Name,
                [nameof(AppCheckout.Title)] = page.Title,
                [nameof(AppCheckout.Language)] = page.Language == "pt-BR" ? "pt-BR" : "en",
                [nameof(AppCheckout.PageUrl)] = url,
                [nameof(AppCheckout.Mount)] = Mount(context.Request),
                [nameof(AppCheckout.Version)] = version,
                [nameof(AppCheckout.Reference)] = reference,
                [nameof(AppCheckout.Amount)] = amount,
                [nameof(AppCheckout.Currency)] = currency,
                [nameof(AppCheckout.Mode)] = merchant.Mode,
            }).ExecuteAsync(context);
            return;
        }
        var posted = new Dictionary<string, string>(StringComparer.Ordinal);
        var form = await AppRequestReader.ReadPostAsync(context.Request, posted, true, ct);
        await (form switch
        {
            string when posted.GetValueOrDefault("amount") == quote.Value && posted.GetValueOrDefault("currency") == currency
                && posted.GetValueOrDefault("mode") == merchant.Mode =>
                await payments.StartAsync(key, merchant, request.UserId, url, reference, currency, amount,
                    new CheckoutReturn(request.Host, request.PathBase), ct) switch
                {
                    CheckoutRedirect target => ReturnAsync(context, target.Location),
                    HostingError error => ErrorAsync(context, error),
                },
            string => ErrorAsync(context, HostingError.Conflict()),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task WebhookAsync(HttpContext context, AppKey key, AppMerchant merchant, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var signature = context.Request.Headers["Stripe-Signature"].ToString();
        await (await AppRequestReader.ReadPostAsync(context.Request, fields, false, ct) switch
        {
            string raw => await payments.ReceiveAsync(key, merchant, raw, signature, ct) switch
            {
                HostingSuccess => Results.NoContent().ExecuteAsync(context),
                HostingError error => ErrorAsync(context, error),
            },
            HostingError error => ErrorAsync(context, error),
        });
    }
}
