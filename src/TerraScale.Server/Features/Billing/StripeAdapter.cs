using System.Text.Json;
using Stripe;
using CheckoutSession = Stripe.Checkout.Session;
using CheckoutSessionCreateOptions = Stripe.Checkout.SessionCreateOptions;
using CheckoutSessionLineItemOptions = Stripe.Checkout.SessionLineItemOptions;
using CheckoutSessionService = Stripe.Checkout.SessionService;
using CheckoutSubscriptionDataOptions = Stripe.Checkout.SessionSubscriptionDataOptions;
using PortalSessionCreateOptions = Stripe.BillingPortal.SessionCreateOptions;
using PortalSessionService = Stripe.BillingPortal.SessionService;

namespace TerraScale.Server.Features.Billing;

public readonly record struct StripeNotConfigured(string Message);

public readonly record struct StripeInvalidSignature(string Message);

public readonly record struct StripeApiFailure(string Message);

public readonly record struct StripeCustomerReady(string CustomerId);

public readonly union EnsureCustomerOutcome(StripeCustomerReady, StripeNotConfigured, StripeApiFailure);

public readonly union CreateCheckoutSessionOutcome(CheckoutSessionResponse, StripeNotConfigured, StripeApiFailure);

public readonly union CreatePortalSessionOutcome(PortalSessionResponse, StripeNotConfigured, StripeApiFailure);

public readonly union VerifyWebhookOutcome(VerifiedStripeEvent, StripeNotConfigured, StripeInvalidSignature);

public sealed class StripeAdapter(ServerConfig config, TimeProvider timeProvider)
{
    public const string UserIdMetadataKey = "userId";
    public const string PlanSlugMetadataKey = "planSlug";

    private const long SignatureToleranceSeconds = 300;

    private readonly StripeClient? _client = config.Stripe.IsConfigured ? new StripeClient(apiKey: config.Stripe.SecretKey) : null;

    private readonly string _webhookSecret = config.Stripe.WebhookSecret;

    public async ValueTask<EnsureCustomerOutcome> EnsureCustomerAsync(
        string email,
        string name,
        string userId,
        string? existingCustomerId,
        CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }
        if (existingCustomerId is { Length: > 0 } existing)
        {
            return new StripeCustomerReady(existing);
        }

        var options = new CustomerCreateOptions
        {
            Email = email,
            Name = name,
            Metadata = new Dictionary<string, string> { [UserIdMetadataKey] = userId },
        };
        var service = new CustomerService(client);
        try
        {
            var customer = await service.CreateAsync(options, cancellationToken: cancellationToken);
            return new StripeCustomerReady(customer.Id);
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return new StripeApiFailure($"Stripe request failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }
    }

    public async ValueTask<CreateCheckoutSessionOutcome> CreateCheckoutSessionAsync(
        string customerId,
        string userId,
        string planSlug,
        string stripePriceId,
        string successUrl,
        string cancelUrl,
        CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var options = new CheckoutSessionCreateOptions
        {
            Mode = "subscription",
            Customer = customerId,
            ClientReferenceId = userId,
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            LineItems = [new CheckoutSessionLineItemOptions { Price = stripePriceId, Quantity = 1 }],
            Metadata = BuildMetadata(userId, planSlug),
            SubscriptionData = new CheckoutSubscriptionDataOptions { Metadata = BuildMetadata(userId, planSlug) },
        };
        var service = new CheckoutSessionService(client);
        try
        {
            var session = await service.CreateAsync(options, cancellationToken: cancellationToken);
            return session.Url is { Length: > 0 } url
                ? new CheckoutSessionResponse(session.Id, url)
                : new StripeApiFailure("Stripe returned a checkout session without a URL.");
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return new StripeApiFailure($"Stripe request failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }
    }

    public async ValueTask<CreatePortalSessionOutcome> CreatePortalSessionAsync(
        string customerId,
        string returnUrl,
        CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var options = new PortalSessionCreateOptions
        {
            Customer = customerId,
            ReturnUrl = returnUrl,
        };
        var service = new PortalSessionService(client);
        try
        {
            var session = await service.CreateAsync(options, cancellationToken: cancellationToken);
            return session.Url is { Length: > 0 } url
                ? new PortalSessionResponse(url)
                : new StripeApiFailure("Stripe returned a portal session without a URL.");
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return new StripeApiFailure($"Stripe request failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }
    }

    public VerifyWebhookOutcome VerifyWebhook(string rawBody, string signatureHeader)
    {
        if (_webhookSecret is not { Length: > 0 } secret)
        {
            return new StripeNotConfigured("Stripe webhook secret is not configured.");
        }
        if (signatureHeader.Length == 0)
        {
            return new StripeInvalidSignature("Missing Stripe-Signature header.");
        }

        try
        {
            var stripeEvent = EventUtility.ConstructEvent(
                rawBody,
                signatureHeader,
                secret,
                SignatureToleranceSeconds,
                timeProvider.GetUtcNow().ToUnixTimeSeconds(),
                throwOnApiVersionMismatch: false);
            using var document = JsonDocument.Parse(rawBody);
            return ToVerifiedEvent(stripeEvent, document.RootElement.Clone());
        }
        catch (StripeException ex)
        {
            return new StripeInvalidSignature(ex.Message);
        }
        catch (JsonException ex)
        {
            return new StripeInvalidSignature($"Webhook payload is not valid JSON: {ex.Message}");
        }
    }

    private static Dictionary<string, string> BuildMetadata(string userId, string planSlug) =>
        new()
        {
            [UserIdMetadataKey] = userId,
            [PlanSlugMetadataKey] = planSlug,
        };

    private static StripeApiFailure ToApiFailure(StripeException ex) =>
        ex.StripeError is { Message: { Length: > 0 } message }
            ? new StripeApiFailure(message)
            : new StripeApiFailure(ex.Message);

    private static VerifiedStripeEvent ToVerifiedEvent(Event stripeEvent, JsonElement payload)
    {
        var bare = new VerifiedStripeEvent(
            stripeEvent.Id,
            stripeEvent.Type,
            payload,
            CustomerId: null,
            SubscriptionId: null,
            UserId: null,
            PlanSlug: null,
            PriceId: null,
            Status: null,
            CurrentPeriodEnd: null,
            CancelAtPeriodEnd: null);

        var data = stripeEvent.Data?.Object;
        if (data is Subscription subscription)
        {
            return FromSubscription(bare, subscription);
        }
        if (data is CheckoutSession session)
        {
            return FromCheckoutSession(bare, session);
        }
        if (data is Invoice invoice)
        {
            return FromInvoice(bare, invoice);
        }
        return bare;
    }

    private static VerifiedStripeEvent FromSubscription(VerifiedStripeEvent bare, Subscription subscription)
    {
        var firstItem = subscription.Items is { Data: [{ } item, ..] } ? item : null;
        return bare with
        {
            CustomerId = NonEmpty(subscription.CustomerId),
            SubscriptionId = NonEmpty(subscription.Id),
            UserId = Metadata(subscription.Metadata, UserIdMetadataKey),
            PlanSlug = Metadata(subscription.Metadata, PlanSlugMetadataKey),
            PriceId = firstItem is { Price: { } price } ? NonEmpty(price.Id) : null,
            Status = NonEmpty(subscription.Status),
            CurrentPeriodEnd = firstItem is { } periodItem ? ToUtcOffset(periodItem.CurrentPeriodEnd) : null,
            CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
        };
    }

    private static VerifiedStripeEvent FromCheckoutSession(VerifiedStripeEvent bare, CheckoutSession session) =>
        bare with
        {
            CustomerId = NonEmpty(session.CustomerId),
            SubscriptionId = NonEmpty(session.SubscriptionId),
            UserId = Metadata(session.Metadata, UserIdMetadataKey) ?? NonEmpty(session.ClientReferenceId),
            PlanSlug = Metadata(session.Metadata, PlanSlugMetadataKey),
            PaymentStatus = NonEmpty(session.PaymentStatus),
        };

    private static VerifiedStripeEvent FromInvoice(VerifiedStripeEvent bare, Invoice invoice)
    {
        var details = invoice.Parent?.SubscriptionDetails;
        return bare with
        {
            CustomerId = NonEmpty(invoice.CustomerId),
            SubscriptionId = details is { } d ? NonEmpty(d.SubscriptionId) : null,
            UserId = details is { } m ? Metadata(m.Metadata, UserIdMetadataKey) : null,
            PlanSlug = details is { } p ? Metadata(p.Metadata, PlanSlugMetadataKey) : null,
        };
    }

    private static string? Metadata(Dictionary<string, string>? metadata, string key) =>
        metadata is not null && metadata.TryGetValue(key, out var value) && value is { Length: > 0 } ? value : null;

    private static string? NonEmpty(string? value) =>
        value is { Length: > 0 } ? value : null;

    private static DateTimeOffset? ToUtcOffset(DateTime value) =>
        value == default ? null : new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
