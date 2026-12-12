using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

public readonly record struct StripeCustomerReady(string CustomerId, string? ReplacedCustomerId = null);

public readonly union EnsureCustomerOutcome(StripeCustomerReady, StripeNotConfigured, StripeApiFailure);

public readonly union UpdateCustomerOutcome(StripeCustomerReady, StripeNotConfigured, StripeApiFailure);

public readonly union CreateCheckoutSessionOutcome(CheckoutSessionOpened, StripeNotConfigured, StripeApiFailure);

public readonly union CreatePortalSessionOutcome(PortalSessionResponse, StripeNotConfigured, StripeApiFailure);

public readonly record struct SubscriptionCancelled(string SubscriptionId, string Status);

public readonly union CancelSubscriptionOutcome(SubscriptionCancelled, StripeNotConfigured, StripeApiFailure);

public readonly union VerifyWebhookOutcome(VerifiedStripeEvent, StripeNotConfigured, StripeInvalidSignature);

public readonly record struct UnreadableStoredEvent(string Reason);

public readonly union StoredEventOutcome(VerifiedStripeEvent, UnreadableStoredEvent);

public sealed partial class StripeAdapter(ServerConfig config, TimeProvider timeProvider, ILogger<StripeAdapter> logger)
{
    public const string UserIdMetadataKey = "userId";
    public const string PlanSlugMetadataKey = "planSlug";

    private const long SignatureToleranceSeconds = 300;

    private const long CheckoutIdempotencyWindowSeconds = 600;

    private readonly StripeClient? _client = config.Stripe is { SecretKey.Length: > 0, WebhookSecret.Length: > 0 }
        ? new StripeClient(apiKey: config.Stripe.SecretKey, apiBase: config.Stripe.ApiBase)
        : null;

    private readonly string _webhookSecret = config.Stripe.WebhookSecret;

    public bool WebhookConfigured => _webhookSecret.Length > 0;

    public bool IsConfigured => _client is not null;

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
        if (existingCustomerId is not { Length: > 0 } existing)
        {
            return await CreateCustomerAsync(client, email, name, userId, $"ts-customer-{userId}", null, cancellationToken);
        }

        var standing = await CustomerStandingAsync(client, existing, cancellationToken);
        return standing switch
        {
            StripeCustomerUsable => new StripeCustomerReady(existing),
            StripeCustomerGone => await CreateCustomerAsync(client, email, name, userId, $"ts-customer-{userId}-after-{existing}", existing, cancellationToken),
            StripeApiFailure f => f,
        };
    }

    private static async ValueTask<EnsureCustomerOutcome> CreateCustomerAsync(
        StripeClient client,
        string email,
        string name,
        string userId,
        string idempotencyKey,
        string? replacedCustomerId,
        CancellationToken cancellationToken)
    {
        var options = new CustomerCreateOptions
        {
            Email = email,
            Name = name,
            Metadata = new Dictionary<string, string> { [UserIdMetadataKey] = userId },
        };
        var service = new CustomerService(client);
        Customer? customer;
        try
        {
            customer = await ReadAsync(() => service.CreateAsync(
                options,
                new RequestOptions { IdempotencyKey = idempotencyKey },
                cancellationToken));
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }

        return customer is { Id: { Length: > 0 } id } && id != replacedCustomerId
            ? new StripeCustomerReady(id, replacedCustomerId)
            : new StripeApiFailure("Stripe answered the customer creation without a new customer id.");
    }

    public async ValueTask<UpdateCustomerOutcome> UpdateCustomerAsync(
        string customerId,
        string? email,
        string? name,
        CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var options = new CustomerUpdateOptions
        {
            Email = email is { Length: > 0 } ? email : null,
            Name = name is { Length: > 0 } ? name : null,
        };
        var service = new CustomerService(client);
        Customer? customer;
        try
        {
            customer = await ReadAsync(() => service.UpdateAsync(customerId, options, cancellationToken: cancellationToken));
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }

        return customer is { Id: { Length: > 0 } id }
            ? new StripeCustomerReady(id)
            : new StripeApiFailure("Stripe answered the customer update without a customer id.");
    }

    public async ValueTask<CreateCheckoutSessionOutcome> CreateCheckoutSessionAsync(
        string customerId,
        string userId,
        PlanInfo plan,
        string successUrl,
        string cancelUrl,
        CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        ArgumentNullException.ThrowIfNull(plan);
        var metadata = BuildMetadata(userId, plan.Slug);
        var line = new CheckoutSessionLineItemOptions { Quantity = 1, Price = plan.StripePriceId };
        if (plan is { Slug: "hobby", StripePriceId: null })
        {
            metadata["inlinePlan"] = "hobby";
            line.PriceData = new()
            {
                Currency = plan.Currency,
                UnitAmount = plan.MonthlyPriceCents,
                Recurring = new() { Interval = "month" },
                ProductData = new() { Name = $"TerraScale {plan.Name}" },
            };
        }

        var options = new CheckoutSessionCreateOptions
        {
            Mode = "subscription",
            BillingAddressCollection = "required",
            CustomerUpdate = new() { Address = "auto", Name = "auto" },
            TaxIdCollection = new() { Enabled = true },
            Customer = customerId,
            ClientReferenceId = userId,
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            LineItems = [line],
            Metadata = metadata,
            SubscriptionData = new CheckoutSubscriptionDataOptions { Metadata = metadata },
        };
        var service = new CheckoutSessionService(client);
        var requestOptions = new RequestOptions { IdempotencyKey = CheckoutIdempotencyKey(customerId, userId, plan.StripePriceId ?? $"{plan.Slug}-{plan.MonthlyPriceCents}", successUrl, cancelUrl) };
        CheckoutSession? session;
        try
        {
            session = await ReadAsync(() => service.CreateAsync(options, requestOptions, cancellationToken));
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }

        return session is { Id: { Length: > 0 } id, Url: { Length: > 0 } url }
            ? new CheckoutSessionOpened(id, url, SessionExpiry(session))
            : new StripeApiFailure("Stripe returned a checkout session without an id or a URL.");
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
        Stripe.BillingPortal.Session? session;
        try
        {
            session = await ReadAsync(() => service.CreateAsync(options, cancellationToken: cancellationToken));
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }

        return session is { Url: { Length: > 0 } url }
            ? new PortalSessionResponse(url)
            : new StripeApiFailure("Stripe returned a portal session without a URL.");
    }

    public async ValueTask<CancelSubscriptionOutcome> CancelSubscriptionAsync(
        string subscriptionId,
        string? customerId,
        string attemptId,
        CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var service = new SubscriptionService(client);
        Subscription? cancelled;
        try
        {
            cancelled = await ReadAsync(() => service.CancelAsync(
                subscriptionId,
                new SubscriptionCancelOptions(),
                new RequestOptions { IdempotencyKey = $"ts-cancel-{subscriptionId}-{attemptId}" },
                cancellationToken));
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return await CustomerVisibleAsync(client, customerId, cancellationToken)
                ? new SubscriptionCancelled(subscriptionId, "canceled")
                : UnverifiedMissing(subscriptionId);
        }
        catch (StripeException ex)
        {
            return await EndedSubscriptionAsync(service, subscriptionId, cancellationToken) is { } alreadyEnded
                ? alreadyEnded
                : ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }

        return Ended(cancelled, subscriptionId) is { } ended
            ? ended
            : await EndedSubscriptionAsync(service, subscriptionId, cancellationToken) is { } confirmed
                ? confirmed
                : new StripeApiFailure("Stripe answered the cancellation without a canceled subscription, and a retrieve did not show it ended.");
    }

    private static async Task<T?> ReadAsync<T>(Func<Task<T>> call)
        where T : class
    {
        try
        {
            return await call();
        }
        catch (NullReferenceException)
        {
            return null;
        }
    }

    private static async ValueTask<SubscriptionCancelled?> EndedSubscriptionAsync(SubscriptionService service, string subscriptionId, CancellationToken cancellationToken)
    {
        Subscription? found;
        try
        {
            found = await ReadAsync(() => service.GetAsync(subscriptionId, cancellationToken: cancellationToken));
        }
        catch (StripeException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        return Ended(found, subscriptionId);
    }

    private static SubscriptionCancelled? Ended(Subscription? subscription, string subscriptionId) =>
        subscription is { Id: { } id, Status: "canceled" or "incomplete_expired" } && id == subscriptionId
            ? new SubscriptionCancelled(id, subscription.Status)
            : null;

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

    private string CheckoutIdempotencyKey(string customerId, string userId, string priceId, string successUrl, string cancelUrl)
    {
        var window = timeProvider.GetUtcNow().ToUnixTimeSeconds() / CheckoutIdempotencyWindowSeconds;
        var material = string.Join(
            '\n',
            customerId,
            userId,
            priceId,
            successUrl,
            cancelUrl,
            window.ToString(CultureInfo.InvariantCulture));
        return $"ts-checkout-v2-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)))}";
    }

    private static Dictionary<string, string> BuildMetadata(string userId, string planSlug) =>
        new()
        {
            [UserIdMetadataKey] = userId,
            [PlanSlugMetadataKey] = planSlug,
        };

    public static StoredEventOutcome ParseStoredEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("id", out _))
        {
            return new UnreadableStoredEvent("The stored payload was compacted.");
        }

        try
        {
            return ToVerifiedEvent(EventUtility.ParseEvent(payload.GetRawText(), throwOnApiVersionMismatch: false), payload);
        }
        catch (StripeException ex)
        {
            return new UnreadableStoredEvent(ex.Message);
        }
        catch (JsonException ex)
        {
            return new UnreadableStoredEvent(ex.Message);
        }
    }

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
            CancelAtPeriodEnd: null,
            Created: ToUtcOffset(stripeEvent.Created));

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
        var firstItem = subscription.Items?.Data?.FirstOrDefault(static item => item.Price?.Recurring?.UsageType != "metered")
            ?? subscription.Items?.Data?.FirstOrDefault();
        var inlineHobby = Metadata(subscription.Metadata, "inlinePlan") == "hobby"
            && Metadata(subscription.Metadata, PlanSlugMetadataKey) == "hobby"
            && firstItem is { Quantity: 1, Price: { Currency: "usd", UnitAmount: BillingStore.HobbyPriceCents, Recurring: { Interval: "month", IntervalCount: 1 } } };
        return bare with
        {
            CustomerId = NonEmpty(subscription.CustomerId),
            SubscriptionId = NonEmpty(subscription.Id),
            UserId = Metadata(subscription.Metadata, UserIdMetadataKey),
            PlanSlug = Metadata(subscription.Metadata, PlanSlugMetadataKey),
            PriceId = !inlineHobby && firstItem is { Price: { } price } ? NonEmpty(price.Id) : null,
            Status = NonEmpty(subscription.Status),
            CurrentPeriodEnd = firstItem is { } periodItem ? ToUtcOffset(periodItem.CurrentPeriodEnd) : null,
            CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
            SubscriptionCreated = ToUtcOffset(subscription.Created),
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
            Invoice = invoice.Id is { Length: > 0 } id
                ? new InvoiceReview(id, invoice.Livemode, invoice.Total, invoice.AmountPaid, NonEmpty(invoice.Currency))
                : null,
            CustomerId = NonEmpty(invoice.CustomerId),
            SubscriptionId = details is { } d ? NonEmpty(d.SubscriptionId) : null,
            UserId = details is { } m ? Metadata(m.Metadata, UserIdMetadataKey) : null,
            PlanSlug = details is { } p ? Metadata(p.Metadata, PlanSlugMetadataKey) : null,
            CurrentPeriodEnd = invoice.Lines?.Data is { } lines
                ? lines
                    .Where(static line => line.Parent?.SubscriptionItemDetails is { Proration: false })
                    .Select(static line => line.Period is { } period ? ToUtcOffset(period.End) : null)
                    .Max()
                : null,
        };
    }

    private static string? Metadata(Dictionary<string, string>? metadata, string key) =>
        metadata is not null && metadata.TryGetValue(key, out var value) && value is { Length: > 0 } ? value : null;

    private static string? NonEmpty(string? value) =>
        value is { Length: > 0 } ? value : null;

    private static DateTimeOffset? ToUtcOffset(DateTime value) =>
        value == default ? null : new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
