using System.Text.Json;
using Stripe;
using Stripe.Checkout;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server.Features.Hosting;

internal static class AppHostedProviderAdapters
{
    internal static async ValueTask<CheckoutCreated> CreateStripeAsync(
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
                : AppMerchantPayments.ProviderError;
        }
        catch (Exception error) when (error is StripeException or HttpRequestException or JsonException
            || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return AppMerchantPayments.ProviderError;
        }
    }

    internal static PaymentEvent VerifyStripe(
        AppKey key, string merchant, string mode, PaymentWebhookRequest request, string secret)
    {
        if (!request.Headers.TryGetValue("Stripe-Signature", out var signature) || signature.Length is 0 or > 2048)
        {
            return AppMerchantPayments.InvalidEvent;
        }

        try
        {
            var received = EventUtility.ConstructEvent(request.Body, signature, secret, tolerance: 300, throwOnApiVersionMismatch: false);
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
                || received.Livemode != session.Livemode || !AppUrlRules.IsField(reference)
                || session.Id is not { Length: > 0 and <= 255 } || session.ClientReferenceId is not { Length: 32 }
                || session.AmountTotal is not (>= 1 and <= 99999999) || session.Currency is not { Length: 3 })
            {
                return AppMerchantPayments.InvalidEvent;
            }
            var payment = new AppPayment(reference, session.ClientReferenceId, (int)session.AmountTotal, session.Currency, mode);
            return new PaymentNotice(payment, session.Id);
        }
        catch (Exception error) when (error is StripeException or JsonException or FormatException or ArgumentException)
        {
            return AppMerchantPayments.InvalidEvent;
        }
    }

    internal static async ValueTask<CheckoutCreated> CreateInfinitePayAsync(
        IHttpClientFactory httpFactory,
        string apiBase,
        string handle,
        string? apiKey,
        string origin,
        string webhookOrigin,
        AppKey key,
        string merchantId,
        CheckoutOrder order,
        bool allowLoopback,
        CancellationToken ct)
    {
        var payment = order.Payment;
        if (!string.Equals(payment.Currency, "brl", StringComparison.OrdinalIgnoreCase))
        {
            return HostingError.Invalid("InfinitePay supports BRL payments only.");
        }

        var orderNsu = EncodeExternalToken(payment.Reference, payment.Receipt);
        var webhookUrl = $"{webhookOrigin}/_pay/webhook/{Uri.EscapeDataString(merchantId)}";
        var client = httpFactory.CreateClient();
        return await InfinitePayClient.CreateLinkAsync(
            client,
            apiBase,
            handle,
            apiKey,
            orderNsu,
            $"{key.Name} · {payment.Reference}",
            payment.Amount,
            origin + order.Page,
            webhookUrl,
            allowLoopback,
            ct) switch
        {
            InfinitePayLinkOpened opened => new CheckoutOpened(opened.Slug, opened.Url),
            ProviderTransportError => AppMerchantPayments.ProviderError,
        };
    }

    internal static async ValueTask<PaymentEvent> VerifyInfinitePayAsync(
        IHttpClientFactory httpFactory,
        string apiBase,
        string handle,
        string? apiKey,
        string merchantId,
        string mode,
        PaymentWebhookRequest request,
        LookupCheckoutOrder lookup,
        CancellationToken ct) =>
        InfinitePayClient.ParseWebhook(request.Body) switch
        {
            InfinitePayWebhookPayload webhook => await VerifyInfinitePayPayloadAsync(
                httpFactory, apiBase, handle, apiKey, merchantId, mode, webhook, lookup, ct),
            ProviderWebhookInvalid => AppMerchantPayments.InvalidEvent,
        };

    private static async ValueTask<PaymentEvent> VerifyInfinitePayPayloadAsync(
        IHttpClientFactory httpFactory,
        string apiBase,
        string handle,
        string? apiKey,
        string merchantId,
        string mode,
        InfinitePayWebhookPayload webhook,
        LookupCheckoutOrder lookup,
        CancellationToken ct)
    {
        if (!TryDecodeExternalToken(webhook.OrderNsu, out var reference, out var receipt))
        {
            return new PaymentIgnored();
        }

        var existing = await lookup(reference, ct);
        if (existing is null || existing.Merchant != merchantId || existing.Payment.Receipt != receipt
            || existing.Payment.Mode != mode || existing.Session.Length == 0)
        {
            return HostingError.Conflict();
        }

        var slug = existing.Session;
        var client = httpFactory.CreateClient();
        var checkedStatus = await InfinitePayClient.CheckPaymentAsync(
            client,
            apiBase,
            handle,
            apiKey,
            webhook.OrderNsu,
            webhook.TransactionNsu,
            webhook.InvoiceSlug,
            ct);
        return checkedStatus switch
        {
            InfinitePayPaymentStatus { Paid: true } status
                when status.OrderNsu == webhook.OrderNsu
                && status.Amount == existing.Payment.Amount
                && status.PaidAmount >= existing.Payment.Amount =>
                new PaymentNotice(new AppPayment(reference, receipt, existing.Payment.Amount, "brl", mode), slug),
            InfinitePayPaymentStatus { Paid: false } => new PaymentIgnored(),
            InfinitePayPaymentStatus => AppMerchantPayments.InvalidEvent,
            ProviderTransportError => AppMerchantPayments.ProviderError,
        };
    }

    internal static async ValueTask<CheckoutCreated> CreateMercadoPagoAsync(
        IHttpClientFactory httpFactory,
        string apiBase,
        string accessToken,
        bool sandbox,
        string origin,
        string webhookOrigin,
        AppKey key,
        string merchantId,
        CheckoutOrder order,
        bool allowLoopback,
        CancellationToken ct)
    {
        var payment = order.Payment;
        var externalRef = EncodeExternalToken(payment.Reference, payment.Receipt);
        var webhookUrl = $"{webhookOrigin}/_pay/webhook/{Uri.EscapeDataString(merchantId)}";
        var client = httpFactory.CreateClient();
        return await MercadoPagoClient.CreatePreferenceAsync(
            client,
            apiBase,
            accessToken,
            sandbox,
            externalRef,
            $"{key.Name} · {payment.Reference}",
            payment.Amount,
            payment.Currency,
            origin + order.Page,
            origin + order.Page,
            webhookUrl,
            "ts-app-" + payment.Receipt,
            allowLoopback,
            ct) switch
        {
            MercadoPagoPreferenceOpened opened => new CheckoutOpened(opened.Id, opened.Url),
            ProviderTransportError => AppMerchantPayments.ProviderError,
        };
    }

    internal static async ValueTask<PaymentEvent> VerifyMercadoPagoAsync(
        IHttpClientFactory httpFactory,
        string apiBase,
        string accessToken,
        string webhookSecret,
        TimeProvider timeProvider,
        string merchantId,
        string mode,
        PaymentWebhookRequest request,
        LookupCheckoutOrder lookup,
        CancellationToken ct) =>
        MercadoPagoClient.VerifyWebhook(request.Headers, request.Query, request.Body, webhookSecret, timeProvider) switch
        {
            MercadoPagoWebhookNotice notice => await VerifyMercadoPagoNoticeAsync(
                httpFactory, apiBase, accessToken, merchantId, mode, notice, lookup, ct),
            ProviderWebhookIgnored => new PaymentIgnored(),
            ProviderWebhookInvalid => AppMerchantPayments.InvalidEvent,
        };

    private static async ValueTask<PaymentEvent> VerifyMercadoPagoNoticeAsync(
        IHttpClientFactory httpFactory,
        string apiBase,
        string accessToken,
        string merchantId,
        string mode,
        MercadoPagoWebhookNotice notice,
        LookupCheckoutOrder lookup,
        CancellationToken ct)
    {
        var client = httpFactory.CreateClient();
        return await MercadoPagoClient.GetPaymentAsync(client, apiBase, accessToken, notice.PaymentId, ct) switch
        {
            MercadoPagoPaymentDetails details => await VerifyMercadoPagoDetailsAsync(merchantId, mode, details, lookup, ct),
            ProviderTransportError => AppMerchantPayments.ProviderError,
        };
    }

    private static async ValueTask<PaymentEvent> VerifyMercadoPagoDetailsAsync(
        string merchantId,
        string mode,
        MercadoPagoPaymentDetails details,
        LookupCheckoutOrder lookup,
        CancellationToken ct)
    {
        if (!string.Equals(details.Status, "approved", StringComparison.OrdinalIgnoreCase))
        {
            return new PaymentIgnored();
        }

        if (!TryDecodeExternalToken(details.ExternalReference, out var reference, out var receipt))
        {
            return new PaymentIgnored();
        }

        var existing = await lookup(reference, ct);
        if (existing is null || existing.Merchant != merchantId || existing.Payment.Receipt != receipt
            || existing.Payment.Mode != mode || existing.Session.Length == 0)
        {
            return HostingError.Conflict();
        }

        if (details.AmountCents != existing.Payment.Amount
            || !string.Equals(details.CurrencyId, existing.Payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return AppMerchantPayments.InvalidEvent;
        }

        return new PaymentNotice(
            new AppPayment(reference, receipt, existing.Payment.Amount, existing.Payment.Currency, mode),
            existing.Session);
    }

    internal static async ValueTask<CheckoutCreated> CreatePolarAsync(
        IHttpClientFactory httpFactory,
        string apiBase,
        string accessToken,
        string productId,
        string origin,
        AppKey key,
        CheckoutOrder order,
        bool allowLoopback,
        CancellationToken ct)
    {
        var payment = order.Payment;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ts_app"] = key.Id,
            ["ts_merchant"] = order.Merchant,
            ["ts_reference"] = payment.Reference,
            ["ts_receipt"] = payment.Receipt,
        };
        var client = httpFactory.CreateClient();
        return await PolarClient.CreateCheckoutAsync(
            client,
            apiBase,
            accessToken,
            productId,
            payment.Amount,
            payment.Currency,
            order.UserId,
            null,
            null,
            origin + order.Page,
            origin + order.Page,
            metadata,
            allowLoopback,
            ct) switch
        {
            PolarCheckoutOpened opened => new CheckoutOpened(opened.Id, opened.Url),
            ProviderTransportError => AppMerchantPayments.ProviderError,
        };
    }

    internal static PaymentEvent VerifyPolar(
        AppKey key,
        string merchantId,
        string mode,
        PaymentWebhookRequest request,
        string webhookSecret,
        TimeProvider timeProvider) =>
        PolarClient.VerifyWebhook(request.Headers, request.Body, webhookSecret, timeProvider) switch
        {
            PolarWebhookEvent polarEvent => VerifyPolarEvent(key, merchantId, mode, polarEvent),
            ProviderWebhookInvalid => AppMerchantPayments.InvalidEvent,
        };

    private static PaymentEvent VerifyPolarEvent(AppKey key, string merchantId, string mode, PolarWebhookEvent polarEvent)
    {
        if (!string.Equals(polarEvent.Type, "order.paid", StringComparison.Ordinal))
        {
            return new PaymentIgnored();
        }

        var data = polarEvent.Data;
        if (!data.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object)
        {
            return new PaymentIgnored();
        }

        if (ReadString(metadata, "ts_app") != key.Id || ReadString(metadata, "ts_merchant") != merchantId)
        {
            return new PaymentIgnored();
        }

        var status = ReadString(data, "status");
        if (!string.Equals(status, "paid", StringComparison.OrdinalIgnoreCase))
        {
            return new PaymentIgnored();
        }

        var reference = ReadString(metadata, "ts_reference");
        var receipt = ReadString(metadata, "ts_receipt");
        var checkoutId = ReadString(data, "checkout_id");
        var currency = ReadString(data, "currency")?.ToLowerInvariant();
        var amount = ReadInt64(data, "subtotal_amount") ?? ReadInt64(data, "total_amount");
        if (!AppUrlRules.IsField(reference)
            || receipt is not { Length: 32 }
            || checkoutId is not { Length: > 0 and <= 255 }
            || currency is not { Length: 3 }
            || amount is not (>= 1 and <= 99999999))
        {
            return AppMerchantPayments.InvalidEvent;
        }

        return new PaymentNotice(new AppPayment(reference, receipt, (int)amount.Value, currency, mode), checkoutId);
    }

    private static string EncodeExternalToken(string reference, string receipt) => $"{reference}.{receipt}";

    private static bool TryDecodeExternalToken(string token, out string reference, out string receipt)
    {
        var dot = token.IndexOf('.');
        if (dot <= 0 || dot != token.LastIndexOf('.'))
        {
            reference = string.Empty;
            receipt = string.Empty;
            return false;
        }

        reference = token[..dot];
        receipt = token[(dot + 1)..];
        return AppUrlRules.IsField(reference) && receipt.Length == 32;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static long? ReadInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed)
            ? parsed
            : null;
}
