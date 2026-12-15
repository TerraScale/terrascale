using System.Text.Json;
using Stripe;
using Stripe.Checkout;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal static class AppMerchantPayments
{
    private sealed record Binding(string ProjectId, string App, string Merchant, string KeyFile, string WebhookFile);
    private static readonly HostingError ProviderError = new(502, "checkout_unavailable", "The payment provider is unavailable.");
    private static readonly HostingError InvalidEvent = new(400, "invalid_payment_event", "Invalid payment event.");

    internal static AppMerchantDirectory Configure(AppOrigins origins, bool local, AppRoutes? routes)
    {
        var path = Environment.GetEnvironmentVariable("TS_APP_PAYMENTS_FILE");
        var simulate = string.Equals(Environment.GetEnvironmentVariable("TS_APP_TEST_PAYMENTS"), "true", StringComparison.OrdinalIgnoreCase);
        if (simulate)
        {
            if (!local || !string.IsNullOrEmpty(path))
            {
                throw new InvalidOperationException("TS_APP_TEST_PAYMENTS requires isolated local hosting without merchant bindings.");
            }
            return AppMerchantDirectory.Local;
        }
        if (string.IsNullOrEmpty(path))
        {
            return AppMerchantDirectory.Disabled;
        }
        if (!Path.IsPathFullyQualified(path) || local)
        {
            throw new InvalidOperationException("Use TS_APP_PAYMENTS_FILE with an absolute path and HTTPS app origins.");
        }

        var bindings = JsonSerializer.Deserialize<Binding[]>(System.IO.File.ReadAllBytes(path), HostingJson.Options)
            ?? throw new InvalidOperationException("Use an array of merchant bindings in TS_APP_PAYMENTS_FILE.");
        var merchants = new Dictionary<AppKey, AppMerchant>();
        foreach (var binding in bindings)
        {
            var key = new AppKey(binding.ProjectId, binding.App);
            if (binding.ProjectId is not { Length: 26 } || !AppOrigins.IsValidName(binding.App)
                || !AppValidation.IsField(binding.Merchant) || origins.Resolve(new Uri(origins.Url(key)).Host) != key
                || !Path.IsPathFullyQualified(binding.KeyFile) || !Path.IsPathFullyQualified(binding.WebhookFile))
            {
                throw new InvalidOperationException("Invalid app, merchant identifier or credential path in TS_APP_PAYMENTS_FILE.");
            }
            var secret = System.IO.File.ReadAllText(binding.KeyFile).Trim();
            var signingSecret = System.IO.File.ReadAllText(binding.WebhookFile).Trim();
            var live = secret.StartsWith("sk_live_", StringComparison.Ordinal) || secret.StartsWith("rk_live_", StringComparison.Ordinal);
            if ((!live && !secret.StartsWith("sk_test_", StringComparison.Ordinal) && !secret.StartsWith("rk_test_", StringComparison.Ordinal))
                || !signingSecret.StartsWith("whsec_", StringComparison.Ordinal) || signingSecret.Length < 16)
            {
                throw new InvalidOperationException("Invalid merchant credentials for hosted app payments.");
            }
            var service = new SessionService(new StripeClient(secret));
            var mode = live ? "stripe" : "stripe_test";
            merchants.Add(key, new AppMerchant(binding.Merchant, mode,
                (order, ct) => ReturnOrigin(origins, routes, key, order.Origin) is { } origin
                    ? CreateAsync(service, origin, key, order, ct)
                    : ValueTask.FromResult<CheckoutCreated>(ProviderError),
                (body, signature) => Verify(key, binding.Merchant, mode, body, signature, signingSecret)));
        }
        return new AppMerchantDirectory(key => merchants.GetValueOrDefault(key));
    }

    private static string? ReturnOrigin(AppOrigins origins, AppRoutes? routes, AppKey key, CheckoutReturn? target)
    {
        if (target is null || origins.Resolve(target.Host) == key && target.PathBase.Length == 0)
        {
            return origins.Url(key);
        }
        return routes?.Resolve(target.Host, target.PathBase, out _) is { } match
            && match.Key == key && match.Prefix == target.PathBase
            ? "https://" + target.Host + match.Prefix
            : null;
    }

    private static async ValueTask<CheckoutCreated> CreateAsync(
        SessionService service, string origin, AppKey key, CheckoutOrder order, CancellationToken ct)
    {
        var payment = order.Payment;
        var options = new SessionCreateOptions
        {
            Mode = "payment",
            ClientReferenceId = payment.Receipt,
            SuccessUrl = origin + order.Page,
            CancelUrl = origin + order.Page,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ts_app"] = key.Id,
                ["ts_merchant"] = order.Merchant,
                ["ts_reference"] = payment.Reference,
            },
            LineItems = [new SessionLineItemOptions
            {
                Quantity = 1,
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = payment.Currency,
                    UnitAmount = payment.Amount,
                    ProductData = new SessionLineItemPriceDataProductDataOptions { Name = $"{key.Name} · {payment.Reference}" },
                },
            }],
        };
        try
        {
            var session = await service.CreateAsync(options, new RequestOptions
            {
                IdempotencyKey = "ts-app-" + payment.Receipt,
            }, ct);
            return session is { Id.Length: > 0, Url.Length: > 0, Mode: "payment", Status: "open" }
                && session.Livemode == (payment.Mode == "stripe") && session.ClientReferenceId == payment.Receipt
                && session.Currency == payment.Currency && session.AmountTotal == payment.Amount
                ? new CheckoutOpened(session.Id, session.Url)
                : ProviderError;
        }
        catch (Exception error) when (error is StripeException or HttpRequestException or JsonException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return ProviderError;
        }
    }

    private static PaymentEvent Verify(AppKey key, string merchant, string mode, string body, string signature, string secret)
    {
        if (signature.Length is 0 or > 2048)
        {
            return InvalidEvent;
        }

        try
        {
            var received = EventUtility.ConstructEvent(body, signature, secret, tolerance: 300, throwOnApiVersionMismatch: false);
            if (received.Type is not ("checkout.session.completed" or "checkout.session.async_payment_succeeded"))
            {
                return new PaymentIgnored();
            }
            if (received.Data?.Object is not Session session || session.Metadata is not { } metadata
                || metadata.GetValueOrDefault("ts_app") != key.Id || metadata.GetValueOrDefault("ts_merchant") != merchant)
            {
                return new PaymentIgnored();
            }
            if (session.PaymentStatus != "paid")
            {
                return new PaymentIgnored();
            }
            var reference = metadata.GetValueOrDefault("ts_reference");
            if (session.Mode != "payment" || session.Status != "complete" || session.Livemode != (mode == "stripe")
                || received.Livemode != session.Livemode || !AppValidation.IsField(reference)
                || session.Id is not { Length: > 0 and <= 255 } || session.ClientReferenceId is not { Length: 32 }
                || session.AmountTotal is not (>= 1 and <= 99999999) || session.Currency is not { Length: 3 })
            {
                return InvalidEvent;
            }
            var payment = new AppPayment(reference, session.ClientReferenceId, (int)session.AmountTotal, session.Currency, mode);
            return new PaymentNotice(payment, session.Id);
        }
        catch (Exception error) when (error is StripeException or JsonException or FormatException or ArgumentException)
        {
            return InvalidEvent;
        }
    }
}
