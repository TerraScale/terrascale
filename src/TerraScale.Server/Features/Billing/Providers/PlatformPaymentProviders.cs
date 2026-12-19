using System.Globalization;
using System.Text.Json;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Features.Billing.Providers;

public readonly record struct ProviderNotConfigured(string Message);

public readonly record struct ProviderPlanUnavailable(string Message);

public readonly record struct ProviderApiFailure(string Message);

public readonly union ProviderCheckoutOutcome(
    CheckoutSessionResponse,
    ProviderNotConfigured,
    ProviderPlanUnavailable,
    ProviderApiFailure,
    BillingStorageError);

public readonly union ProviderPortalOutcome(PortalSessionResponse, ProviderNotConfigured, ProviderApiFailure);

public readonly union ProviderWebhookOutcome(
    VerifiedStripeEvent,
    ProviderWebhookIgnored,
    ProviderNotConfigured,
    ProviderWebhookInvalid,
    ProviderApiFailure,
    BillingStorageError);

public sealed class PlatformPaymentProviders(
    ServerConfig config,
    BillingStore billingStore,
    StripeAdapter stripe,
    IHttpClientFactory httpFactory,
    TimeProvider timeProvider)
{
    private const int PrepaidPassDays = 30;
    private const int PendingCheckoutHours = 24;

    public IReadOnlyList<PaymentProviderInfo> ListProviders()
    {
        var list = new List<PaymentProviderInfo>(4);
        if (stripe.IsConfigured)
        {
            List<string> slugs = ["hobby"];
            if (config.Stripe.ProPriceId.Length > 0)
            {
                slugs.Add("pro");
            }

            list.Add(new PaymentProviderInfo(
                PaymentProviderIds.Stripe,
                "Stripe",
                "subscription",
                "usd",
                SupportsRecurring: true,
                SupportsPortal: true,
                SupportsPix: false,
                slugs));
        }

        var polar = config.PaymentProviders.Polar;
        if (polar.IsConfigured)
        {
            list.Add(new PaymentProviderInfo(
                PaymentProviderIds.Polar,
                "Polar",
                "subscription",
                "usd",
                SupportsRecurring: true,
                SupportsPortal: true,
                SupportsPix: false,
                polar.PlanSlugs));
        }

        var infinitePay = config.PaymentProviders.InfinitePay;
        if (infinitePay.IsConfigured)
        {
            list.Add(new PaymentProviderInfo(
                PaymentProviderIds.InfinitePay,
                "InfinitePay (Pix)",
                "prepaid_30d",
                "brl",
                SupportsRecurring: false,
                SupportsPortal: false,
                SupportsPix: true,
                infinitePay.PlanSlugs,
                BrlPrices(infinitePay.HobbyPriceBrlCents, infinitePay.ProPriceBrlCents)));
        }

        var mercadoPago = config.PaymentProviders.MercadoPago;
        if (mercadoPago.IsConfigured)
        {
            list.Add(new PaymentProviderInfo(
                PaymentProviderIds.MercadoPago,
                "Mercado Pago",
                "prepaid_30d",
                "brl",
                SupportsRecurring: false,
                SupportsPortal: false,
                SupportsPix: true,
                mercadoPago.PlanSlugs,
                BrlPrices(mercadoPago.HobbyPriceBrlCents, mercadoPago.ProPriceBrlCents)));
        }

        return list;
    }

    public async ValueTask<ProviderCheckoutOutcome> CreateInfinitePayCheckoutAsync(
        AuthenticatedUser user,
        PlanInfo plan,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        var cfg = config.PaymentProviders.InfinitePay;
        if (!cfg.IsConfigured)
        {
            return new ProviderNotConfigured("InfinitePay Pix billing is not configured.");
        }

        if (cfg.PriceForPlanBrlCents(plan.Slug) is not { } amountBrlCents)
        {
            return new ProviderPlanUnavailable($"Plan '{plan.Slug}' is not available via InfinitePay Pix.");
        }

        var now = timeProvider.GetUtcNow();
        var orderId = $"tsip_{Guid.NewGuid():N}";
        var recorded = await billingStore.RecordProviderCheckoutAsync(
            PaymentProviderIds.InfinitePay,
            orderId,
            user.UserId,
            plan.Slug,
            amountBrlCents,
            "brl",
            now.AddHours(PendingCheckoutHours),
            cancellationToken);
        if (recorded is BillingStorageError storageError)
        {
            return storageError;
        }

        var webhookUrl = $"{config.PublicUrl.TrimEnd('/')}/billing/webhook/infinitepay";
        var client = httpFactory.CreateClient();
        return await InfinitePayClient.CreateLinkAsync(
            client,
            cfg.ApiBase,
            cfg.Handle,
            cfg.ApiKey,
            orderId,
            $"TerraScale {plan.Name} (30 days · Pix)",
            amountBrlCents,
            request.SuccessUrl,
            webhookUrl,
            config.IsLocalDev,
            cancellationToken) switch
        {
            InfinitePayLinkOpened opened => new CheckoutSessionResponse(opened.Slug, opened.Url, PaymentProviderIds.InfinitePay),
            ProviderTransportError error => new ProviderApiFailure(error.Message),
        };
    }

    public async ValueTask<ProviderCheckoutOutcome> CreateMercadoPagoCheckoutAsync(
        AuthenticatedUser user,
        PlanInfo plan,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        var cfg = config.PaymentProviders.MercadoPago;
        if (!cfg.IsConfigured)
        {
            return new ProviderNotConfigured("Mercado Pago billing is not configured.");
        }

        if (cfg.PriceForPlanBrlCents(plan.Slug) is not { } amountBrlCents)
        {
            return new ProviderPlanUnavailable($"Plan '{plan.Slug}' is not available via Mercado Pago.");
        }

        var now = timeProvider.GetUtcNow();
        var orderId = $"tsmp_{Guid.NewGuid():N}";
        var recorded = await billingStore.RecordProviderCheckoutAsync(
            PaymentProviderIds.MercadoPago,
            orderId,
            user.UserId,
            plan.Slug,
            amountBrlCents,
            "brl",
            now.AddHours(PendingCheckoutHours),
            cancellationToken);
        if (recorded is BillingStorageError storageError)
        {
            return storageError;
        }

        var webhookUrl = $"{config.PublicUrl.TrimEnd('/')}/billing/webhook/mercadopago";
        var client = httpFactory.CreateClient();
        return await MercadoPagoClient.CreatePreferenceAsync(
            client,
            cfg.ApiBase,
            cfg.AccessToken,
            cfg.Sandbox,
            orderId,
            $"TerraScale {plan.Name} (30 days)",
            amountBrlCents,
            "brl",
            request.SuccessUrl,
            request.CancelUrl,
            webhookUrl,
            orderId,
            config.IsLocalDev,
            cancellationToken) switch
        {
            MercadoPagoPreferenceOpened opened => new CheckoutSessionResponse(opened.Id, opened.Url, PaymentProviderIds.MercadoPago),
            ProviderTransportError error => new ProviderApiFailure(error.Message),
        };
    }

    public async ValueTask<ProviderCheckoutOutcome> CreatePolarCheckoutAsync(
        AuthenticatedUser user,
        PlanInfo plan,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        var cfg = config.PaymentProviders.Polar;
        if (!cfg.IsConfigured)
        {
            return new ProviderNotConfigured("Polar billing is not configured.");
        }

        if (cfg.ProductForPlan(plan.Slug) is not { Length: > 0 } productId)
        {
            return new ProviderPlanUnavailable($"Plan '{plan.Slug}' has no Polar product configured.");
        }

        var name = user.Name.Trim() is { Length: > 0 } trimmed ? trimmed : user.Email;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["userId"] = user.UserId,
            ["planSlug"] = plan.Slug,
        };
        var client = httpFactory.CreateClient();
        return await PolarClient.CreateCheckoutAsync(
            client,
            cfg.ApiBase,
            cfg.AccessToken,
            productId,
            null,
            null,
            user.UserId,
            user.Email,
            name,
            request.SuccessUrl,
            request.CancelUrl,
            metadata,
            config.IsLocalDev,
            cancellationToken) switch
        {
            PolarCheckoutOpened opened => new CheckoutSessionResponse(opened.Id, opened.Url, PaymentProviderIds.Polar),
            ProviderTransportError error => new ProviderApiFailure(error.Message),
        };
    }

    public async ValueTask<ProviderPortalOutcome> CreatePolarPortalAsync(
        string? customerId,
        string userId,
        CancellationToken cancellationToken)
    {
        var cfg = config.PaymentProviders.Polar;
        if (!cfg.IsConfigured)
        {
            return new ProviderNotConfigured("Polar billing is not configured.");
        }

        var polarCustomerId = customerId is { Length: > 0 } && customerId.StartsWith(PaymentProviderIds.PolarPrefix, StringComparison.Ordinal)
            ? PaymentProviderIds.StripPrefix(customerId, PaymentProviderIds.PolarPrefix)
            : null;
        var client = httpFactory.CreateClient();
        return await PolarClient.CreateCustomerSessionAsync(
            client,
            cfg.ApiBase,
            cfg.AccessToken,
            polarCustomerId,
            userId,
            config.IsLocalDev,
            cancellationToken) switch
        {
            PolarPortalOpened opened => new PortalSessionResponse(opened.Url),
            ProviderTransportError error => new ProviderApiFailure(error.Message),
        };
    }

    public async ValueTask<ProviderWebhookOutcome> VerifyInfinitePayWebhookAsync(
        string rawBody,
        CancellationToken cancellationToken)
    {
        var cfg = config.PaymentProviders.InfinitePay;
        if (!cfg.IsConfigured)
        {
            return new ProviderNotConfigured("InfinitePay Pix billing is not configured.");
        }

        return InfinitePayClient.ParseWebhook(rawBody) switch
        {
            InfinitePayWebhookPayload webhook => await VerifyInfinitePayPendingAsync(cfg, rawBody, webhook, cancellationToken),
            ProviderWebhookInvalid invalid => invalid,
        };
    }

    private async ValueTask<ProviderWebhookOutcome> VerifyInfinitePayPendingAsync(
        InfinitePayConfig cfg,
        string rawBody,
        InfinitePayWebhookPayload webhook,
        CancellationToken cancellationToken) =>
        await billingStore.FindProviderCheckoutAsync(PaymentProviderIds.InfinitePay, webhook.OrderNsu, cancellationToken) switch
        {
            ProviderCheckoutPending pending => await VerifyInfinitePayStatusAsync(cfg, rawBody, webhook, pending, cancellationToken),
            BillingNotFound => new ProviderWebhookInvalid("Unknown InfinitePay order_nsu."),
            BillingStorageError storageError => storageError,
        };

    private async ValueTask<ProviderWebhookOutcome> VerifyInfinitePayStatusAsync(
        InfinitePayConfig cfg,
        string rawBody,
        InfinitePayWebhookPayload webhook,
        ProviderCheckoutPending pending,
        CancellationToken cancellationToken)
    {
        var client = httpFactory.CreateClient();
        return await InfinitePayClient.CheckPaymentAsync(
            client,
            cfg.ApiBase,
            cfg.Handle,
            cfg.ApiKey,
            webhook.OrderNsu,
            webhook.TransactionNsu,
            webhook.InvoiceSlug,
            cancellationToken) switch
        {
            InfinitePayPaymentStatus { Paid: false } => new ProviderWebhookIgnored(),
            InfinitePayPaymentStatus status when status.OrderNsu != pending.OrderId || status.Amount != pending.AmountCents || status.PaidAmount < pending.AmountCents =>
                new ProviderWebhookInvalid("InfinitePay payment check amount or order mismatch."),
            InfinitePayPaymentStatus => BuildInfinitePayEvent(rawBody, webhook, pending),
            ProviderTransportError error => new ProviderApiFailure(error.Message),
        };
    }

    private VerifiedStripeEvent BuildInfinitePayEvent(string rawBody, InfinitePayWebhookPayload webhook, ProviderCheckoutPending pending)
    {
        var now = timeProvider.GetUtcNow();
        using var payloadDoc = JsonDocument.Parse(rawBody);
        return new VerifiedStripeEvent(
            $"ip_{webhook.TransactionNsu}",
            "customer.subscription.created",
            payloadDoc.RootElement.Clone(),
            $"{PaymentProviderIds.InfinitePayPrefix}{pending.UserId}",
            $"{PaymentProviderIds.InfinitePayPrefix}{pending.OrderId}",
            pending.UserId,
            pending.PlanSlug,
            null,
            "active",
            now.AddDays(PrepaidPassDays),
            CancelAtPeriodEnd: true,
            PaymentStatus: "paid",
            Created: now,
            SubscriptionCreated: now);
    }

    public async ValueTask<ProviderWebhookOutcome> VerifyMercadoPagoWebhookAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        string rawBody,
        CancellationToken cancellationToken)
    {
        var cfg = config.PaymentProviders.MercadoPago;
        if (!cfg.IsConfigured)
        {
            return new ProviderNotConfigured("Mercado Pago billing is not configured.");
        }

        return MercadoPagoClient.VerifyWebhook(headers, query, rawBody, cfg.WebhookSecret, timeProvider) switch
        {
            MercadoPagoWebhookNotice notice => await VerifyMercadoPagoPaymentAsync(cfg, rawBody, notice, cancellationToken),
            ProviderWebhookIgnored ignored => ignored,
            ProviderWebhookInvalid invalid => invalid,
        };
    }

    private async ValueTask<ProviderWebhookOutcome> VerifyMercadoPagoPaymentAsync(
        MercadoPagoConfig cfg,
        string rawBody,
        MercadoPagoWebhookNotice notice,
        CancellationToken cancellationToken)
    {
        var client = httpFactory.CreateClient();
        return await MercadoPagoClient.GetPaymentAsync(client, cfg.ApiBase, cfg.AccessToken, notice.PaymentId, cancellationToken) switch
        {
            MercadoPagoPaymentDetails payment when !string.Equals(payment.Status, "approved", StringComparison.OrdinalIgnoreCase) =>
                new ProviderWebhookIgnored(),
            MercadoPagoPaymentDetails payment => await VerifyMercadoPagoPendingAsync(rawBody, payment, cancellationToken),
            ProviderTransportError error => new ProviderApiFailure(error.Message),
        };
    }

    private async ValueTask<ProviderWebhookOutcome> VerifyMercadoPagoPendingAsync(
        string rawBody,
        MercadoPagoPaymentDetails payment,
        CancellationToken cancellationToken) =>
        await billingStore.FindProviderCheckoutAsync(PaymentProviderIds.MercadoPago, payment.ExternalReference, cancellationToken) switch
        {
            ProviderCheckoutPending pending when !string.Equals(payment.CurrencyId, pending.Currency, StringComparison.OrdinalIgnoreCase)
                || payment.AmountCents < pending.AmountCents =>
                new ProviderWebhookInvalid("Mercado Pago payment amount or currency mismatch."),
            ProviderCheckoutPending pending => BuildMercadoPagoEvent(rawBody, payment, pending),
            BillingNotFound => new ProviderWebhookIgnored(),
            BillingStorageError storageError => storageError,
        };

    private VerifiedStripeEvent BuildMercadoPagoEvent(string rawBody, MercadoPagoPaymentDetails payment, ProviderCheckoutPending pending)
    {
        var paidAt = payment.DateApproved ?? timeProvider.GetUtcNow();
        using var payloadDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rawBody) ? "{}" : rawBody);
        return new VerifiedStripeEvent(
            $"mp_{payment.Id}",
            "customer.subscription.created",
            payloadDoc.RootElement.Clone(),
            $"{PaymentProviderIds.MercadoPagoPrefix}{pending.UserId}",
            $"{PaymentProviderIds.MercadoPagoPrefix}{pending.OrderId}",
            pending.UserId,
            pending.PlanSlug,
            null,
            "active",
            paidAt.AddDays(PrepaidPassDays),
            CancelAtPeriodEnd: true,
            PaymentStatus: "paid",
            Created: paidAt,
            SubscriptionCreated: paidAt);
    }

    public ProviderWebhookOutcome VerifyPolarWebhook(
        IReadOnlyDictionary<string, string> headers,
        string rawBody)
    {
        var cfg = config.PaymentProviders.Polar;
        if (!cfg.WebhookConfigured)
        {
            return new ProviderNotConfigured("Polar webhook secret is not configured.");
        }

        return PolarClient.VerifyWebhook(headers, rawBody, cfg.WebhookSecret, timeProvider) switch
        {
            PolarWebhookEvent polarEvent => BuildPolarEvent(cfg, polarEvent),
            ProviderWebhookInvalid invalid => invalid,
        };
    }

    private static ProviderWebhookOutcome BuildPolarEvent(PolarConfig cfg, PolarWebhookEvent polarEvent)
    {
        var eventType = polarEvent.Type switch
        {
            "subscription.created" => "customer.subscription.created",
            "subscription.updated" or "subscription.active" or "subscription.uncanceled" => "customer.subscription.updated",
            "subscription.canceled" or "subscription.revoked" => "customer.subscription.deleted",
            _ => null,
        };
        if (eventType is null)
        {
            return new ProviderWebhookIgnored();
        }

        var data = polarEvent.Data;
        var subId = ReadString(data, "id");
        if (subId is not { Length: > 0 })
        {
            return new ProviderWebhookInvalid("Polar subscription webhook is missing id.");
        }

        var polarCustomerId = ReadString(data, "customer_id");
        string? userId = null;
        if (data.TryGetProperty("customer", out var customer) && customer.ValueKind == JsonValueKind.Object)
        {
            userId = ReadString(customer, "external_id");
            polarCustomerId ??= ReadString(customer, "id");
        }

        string? metadataPlanSlug = null;
        if (data.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            userId ??= ReadString(metadata, "userId");
            metadataPlanSlug = ReadString(metadata, "planSlug");
        }

        var productId = ReadString(data, "product_id");
        var planSlug = cfg.PlanForProduct(productId) ?? metadataPlanSlug;
        var rawStatus = ReadString(data, "status");
        var mappedStatus = polarEvent.Type == "subscription.revoked"
            ? "canceled"
            : MapPolarStatus(rawStatus);
        var periodEnd = ReadDate(data, "current_period_end");
        var createdAt = ReadDate(data, "created_at") ?? polarEvent.Timestamp;
        var cancelAtPeriodEnd = ReadBool(data, "cancel_at_period_end") ?? false;
        if (polarEvent.Type == "subscription.canceled" && mappedStatus is "active" or "trialing")
        {
            eventType = "customer.subscription.updated";
            cancelAtPeriodEnd = true;
        }

        return new VerifiedStripeEvent(
            $"polar_{polarEvent.WebhookId}",
            eventType,
            polarEvent.Raw,
            polarCustomerId is { Length: > 0 } cid ? $"{PaymentProviderIds.PolarPrefix}{cid}" : null,
            $"{PaymentProviderIds.PolarPrefix}{subId}",
            userId,
            planSlug,
            null,
            mappedStatus,
            periodEnd,
            cancelAtPeriodEnd,
            PaymentStatus: mappedStatus == "active" ? "paid" : null,
            Created: polarEvent.Timestamp,
            SubscriptionCreated: createdAt);
    }

    private static string MapPolarStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "active" => "active",
            "trialing" => "trialing",
            "past_due" => "past_due",
            "unpaid" => "unpaid",
            "canceled" or "revoked" => "canceled",
            "incomplete" => "incomplete",
            "incomplete_expired" => "incomplete_expired",
            _ => "incomplete",
        };

    private static Dictionary<string, long> BrlPrices(long hobbyCents, long proCents) =>
        new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["hobby"] = hobbyCents,
            ["pro"] = proCents,
        };

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static bool? ReadBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static DateTimeOffset? ReadDate(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
