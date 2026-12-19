using System.Security.Cryptography;
using System.Text.Json;
using Stripe;
using TerraScale.Server.Infrastructure;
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

public readonly union EnsureCustomerOutcome(StripeCustomerReady, CustomerShared, StripeNotConfigured, StripeApiFailure);

public readonly union UpdateCustomerOutcome(StripeCustomerReady, CustomerShared, StripeCustomerGone, StripeNotConfigured, StripeApiFailure);

public readonly record struct StripeSubscriptionExists;

public readonly union CreateCheckoutSessionOutcome(CheckoutSessionOpened, StripeSubscriptionExists, CustomerShared, StripeNotConfigured, StripeApiFailure);

public readonly union ExistingCustomerCheckoutOutcome(CheckoutSessionOpened, StripeCustomerGone, StripeSubscriptionExists, CustomerShared, StripeNotConfigured, StripeApiFailure);

public readonly union CreatePortalSessionOutcome(PortalSessionResponse, CustomerShared, StripeCustomerGone, StripeNotConfigured, StripeApiFailure);

public readonly record struct SubscriptionCancelled(string SubscriptionId, string Status);

public readonly union CancelSubscriptionOutcome(SubscriptionCancelled, StripeNotConfigured, StripeApiFailure);

public readonly union VerifyWebhookOutcome(VerifiedStripeEvent, StripeNotConfigured, StripeInvalidSignature);

public readonly record struct UnreadableStoredEvent(string Reason);

public readonly union StoredEventOutcome(VerifiedStripeEvent, UnreadableStoredEvent);

public sealed partial class StripeAdapter
{
    public const string UserIdMetadataKey = "userId";
    public const string PlanSlugMetadataKey = "planSlug";

    private const long SignatureToleranceSeconds = 300;

    private const string CheckoutRequestKey = "checkoutRequest";

    private readonly record struct StripeServices(
        StripeClient Client,
        CustomerService Customers,
        CheckoutSessionService CheckoutSessions,
        SubscriptionService Subscriptions,
        PortalSessionService PortalSessions);

    private readonly ServerConfig config;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<StripeAdapter> logger;
    private readonly StripeClient? _client;
    private readonly StripeServices? _services;
    private readonly string _webhookSecret;

    public StripeAdapter(ServerConfig config, TimeProvider timeProvider, ILogger<StripeAdapter> logger)
    {
        this.config = config;
        this.timeProvider = timeProvider;
        this.logger = logger;
        _webhookSecret = config.Stripe.WebhookSecret;
        if (config.Stripe is { SecretKey.Length: > 0, WebhookSecret.Length: > 0 })
        {
            var client = new StripeClient(apiKey: config.Stripe.SecretKey, apiBase: config.Stripe.ApiBase);
            _client = client;
            _services = new StripeServices(
                client,
                new CustomerService(client),
                new CheckoutSessionService(client),
                new SubscriptionService(client),
                new PortalSessionService(client));
        }
    }

    public bool WebhookConfigured => _webhookSecret.Length > 0;

    public bool IsConfigured => _services is not null;

    public bool CheckoutConfigured => _services is not null && config.Stripe.IsConfigured;

    private string CheckoutNotConfiguredMessage() =>
        _services is not null && !config.Stripe.PriceIdsValid
            ? "Stripe billing is not configured with distinct valid plan price IDs."
            : "Stripe billing is not configured.";

    public async ValueTask<EnsureCustomerOutcome> EnsureCustomerAsync(
        string email,
        string name,
        string userId,
        string? existingCustomerId,
        CancellationToken cancellationToken)
    {
        if (!CheckoutConfigured || _services is not { } services)
        {
            return new StripeNotConfigured(CheckoutNotConfiguredMessage());
        }
        if (existingCustomerId is not { Length: > 0 } existing)
        {
            return await CreateCustomerAsync(services.Customers, email, name, userId, $"ts-customer-{userId}", null, cancellationToken);
        }

        var standing = await CustomerStandingAsync(services.Customers, existing, userId, cancellationToken);
        return standing switch
        {
            StripeCustomerUsable => new StripeCustomerReady(existing),
            StripeCustomerGone => await CreateCustomerAsync(services.Customers, email, name, userId, $"ts-customer-{userId}-after-{existing}", existing, cancellationToken),
            CustomerShared shared => shared,
            StripeApiFailure f => f,
        };
    }

    private static async ValueTask<EnsureCustomerOutcome> CreateCustomerAsync(
        CustomerService service,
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
        string userId,
        string? email,
        string? name,
        CancellationToken cancellationToken)
    {
        if (_services is not { } services)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var standing = await CustomerStandingAsync(services.Customers, customerId, userId, cancellationToken);
        switch (standing)
        {
            case StripeCustomerGone gone:
                return gone;
            case CustomerShared shared:
                return shared;
            case StripeApiFailure f:
                return f;
            case StripeCustomerUsable:
                break;
        }

        var options = new CustomerUpdateOptions
        {
            Email = email is { Length: > 0 } ? email : null,
            Name = name is { Length: > 0 } ? name : null,
        };
        Customer? customer;
        try
        {
            customer = await ReadAsync(() => services.Customers.UpdateAsync(customerId, options, cancellationToken: cancellationToken));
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

    public async ValueTask<ExistingCustomerCheckoutOutcome> CreateCheckoutForExistingCustomerAsync(
        string customerId,
        string userId,
        PlanInfo plan,
        string successUrl,
        string cancelUrl,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!CheckoutConfigured || _services is not { } services)
        {
            return new StripeNotConfigured(CheckoutNotConfiguredMessage());
        }

        var options = BuildCheckoutOptions(customerId, userId, plan, successUrl, cancelUrl);
        var standingTask = CustomerStandingAsync(services.Customers, customerId, userId, cancellationToken).AsTask();
        var sessionsTask = ListOpenSessionsAsync(customerId, cancellationToken, includeLatest: true).AsTask();
        var subsTask = ListAllAsync(customerId, static _ => ValueTask.CompletedTask, cancellationToken).AsTask();
        await Task.WhenAll(standingTask, sessionsTask, subsTask);
        switch (await standingTask)
        {
            case StripeCustomerGone gone:
                return gone;
            case CustomerShared shared:
                return shared;
            case StripeApiFailure failure:
                return failure;
            case StripeCustomerUsable:
                break;
        }

        var listed = await sessionsTask;
        var initialSubs = await subsTask;
        var created = listed switch
        {
            SessionsListed sessions => await PrepareCheckoutAsync(sessions, initialSubs, options, cancellationToken),
            StripeCustomerNotVisible hidden => new StripeApiFailure(hidden.Reason),
            StripeOwnerFailure refused => new StripeApiFailure(refused.Reason),
            StripeNotConfigured nc => nc,
            StripeApiFailure f => f,
        };
        return created switch
        {
            CheckoutSessionOpened opened => opened,
            StripeSubscriptionExists exists => exists,
            CustomerShared shared => shared,
            StripeNotConfigured nc => nc,
            StripeApiFailure f => f,
        };
    }

    public async ValueTask<CreateCheckoutSessionOutcome> CreateCheckoutSessionAsync(
        string customerId,
        string userId,
        PlanInfo plan,
        string successUrl,
        string cancelUrl,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!CheckoutConfigured)
        {
            return new StripeNotConfigured(CheckoutNotConfiguredMessage());
        }

        var options = BuildCheckoutOptions(customerId, userId, plan, successUrl, cancelUrl);
        var sessionsTask = ListOpenSessionsAsync(customerId, cancellationToken, includeLatest: true).AsTask();
        var subsTask = ListAllAsync(customerId, static _ => ValueTask.CompletedTask, cancellationToken).AsTask();
        await Task.WhenAll(sessionsTask, subsTask);
        var listed = await sessionsTask;
        var initialSubs = await subsTask;
        return listed switch
        {
            SessionsListed sessions => await PrepareCheckoutAsync(sessions, initialSubs, options, cancellationToken),
            StripeCustomerNotVisible hidden => new StripeApiFailure(hidden.Reason),
            StripeOwnerFailure refused => new StripeApiFailure(refused.Reason),
            StripeNotConfigured nc => nc,
            StripeApiFailure f => f,
        };
    }

    private static CheckoutSessionCreateOptions BuildCheckoutOptions(
        string customerId,
        string userId,
        PlanInfo plan,
        string successUrl,
        string cancelUrl)
    {
        var priceIdentity = plan.StripePriceId ?? $"{plan.Slug}:{plan.MonthlyPriceCents}:{plan.Currency}";
        var fingerprint = CheckoutHash(customerId, userId, plan.Slug, priceIdentity, successUrl, cancelUrl);
        var metadata = BuildMetadata(userId, plan.Slug);
        var subscriptionMetadata = BuildMetadata(userId, plan.Slug);
        var line = new CheckoutSessionLineItemOptions { Quantity = 1, Price = plan.StripePriceId };
        if (plan is { Slug: "hobby", StripePriceId: null })
        {
            metadata["inlinePlan"] = "hobby";
            subscriptionMetadata["inlinePlan"] = "hobby";
            line.PriceData = new()
            {
                Currency = plan.Currency,
                UnitAmount = plan.MonthlyPriceCents,
                Recurring = new() { Interval = "month" },
                ProductData = new() { Name = $"TerraScale {plan.Name}" },
            };
        }

        metadata[CheckoutRequestKey] = fingerprint;
        return new CheckoutSessionCreateOptions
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
            SubscriptionData = new CheckoutSubscriptionDataOptions { Metadata = subscriptionMetadata },
        };
    }

    private async ValueTask<CreateCheckoutSessionOutcome> PrepareCheckoutAsync(
        SessionsListed sessions,
        ListAllOutcome initialSubs,
        CheckoutSessionCreateOptions options,
        CancellationToken cancellationToken)
    {
        var userId = options.ClientReferenceId;
        if (sessions.Items.Any(session => HasForeignSessionOwner(session, userId)))
        {
            return new CustomerShared();
        }

        var subscriptions = sessions.Items.Where(static session => session.Mode == "subscription").ToArray();
        var reuse = subscriptions.FirstOrDefault(session =>
            session.ClientReferenceId == userId
            && Metadata(session.Metadata, UserIdMetadataKey) == userId
            && Metadata(session.Metadata, CheckoutRequestKey) == options.Metadata[CheckoutRequestKey]
            && Metadata(session.Metadata, PlanSlugMetadataKey) == options.Metadata[PlanSlugMetadataKey]
            && session.Url is { Length: > 0 }
            && SessionExpiry(session) > timeProvider.GetUtcNow() + TimeSpan.FromMinutes(5));
        var stale = subscriptions.Where(session => session.Id != reuse?.Id).ToArray();
        var listed = initialSubs;
        if (stale.Length > 0)
        {
            if (await ExpireStaleSessionsAsync(stale, cancellationToken) is { } stop)
            {
                return stop;
            }

            if (!AlreadyBlocksCheckout(initialSubs, userId))
            {
                listed = await ListAllAsync(options.Customer, static _ => ValueTask.CompletedTask, cancellationToken);
            }
        }

        return listed switch
        {
            ListComplete all when all.Items.Any(item => Standing(item.Subscription) is { UserId: { } owner } && owner != userId) => new CustomerShared(),
            ListComplete all when all.Items.Any(static item => !Standing(item.Subscription).Ended) => await BlockCheckoutAsync(reuse, cancellationToken),
            ListComplete when reuse is not null => new CheckoutSessionOpened(reuse.Id, reuse.Url, SessionExpiry(reuse), Reused: true),
            ListComplete => await OpenCheckoutAsync(options, sessions.LatestId, cancellationToken),
            StripeCustomerNotVisible hidden => new StripeApiFailure(hidden.Reason),
            StripeOwnerFailure refused => new StripeApiFailure(refused.Reason),
            StripeNotConfigured nc => nc,
            StripeApiFailure f => f,
        };
    }

    private async ValueTask<StripeApiFailure?> ExpireStaleSessionsAsync(CheckoutSession[] stale, CancellationToken cancellationToken)
    {
        if (stale.Length == 1)
        {
            return await ExpireSessionAsync(stale[0].Id, cancellationToken, requireExpired: true) switch
            {
                SessionClosed => (StripeApiFailure?)null,
                StripeApiFailure failed => failed,
            };
        }

        var tasks = new Task<SessionExpireOutcome>[stale.Length];
        for (var i = 0; i < stale.Length; i++)
        {
            tasks[i] = ExpireSessionAsync(stale[i].Id, cancellationToken, requireExpired: true).AsTask();
        }

        await Task.WhenAll(tasks);
        for (var i = 0; i < tasks.Length; i++)
        {
            if (await tasks[i] is StripeApiFailure failed)
            {
                return failed;
            }
        }

        return null;
    }

    private static bool AlreadyBlocksCheckout(ListAllOutcome outcome, string userId) =>
        outcome is ListComplete all
        && (all.Items.Any(item => Standing(item.Subscription) is { UserId: { } owner } && owner != userId)
            || all.Items.Any(static item => !Standing(item.Subscription).Ended));

    private async ValueTask<CreateCheckoutSessionOutcome> BlockCheckoutAsync(CheckoutSession? reuse, CancellationToken cancellationToken)
    {
        if (reuse is null)
        {
            return new StripeSubscriptionExists();
        }

        return (await ExpireSessionAsync(reuse.Id, cancellationToken)) switch
        {
            SessionClosed => new StripeSubscriptionExists(),
            StripeApiFailure failure => failure,
        };
    }

    private async ValueTask<CreateCheckoutSessionOutcome> OpenCheckoutAsync(
        CheckoutSessionCreateOptions options,
        string? latestId,
        CancellationToken cancellationToken)
    {
        if (_services is not { } services)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var requestOptions = new RequestOptions
        {
            IdempotencyKey = $"ts-checkout-v4-{CheckoutHash(options.Customer, options.ClientReferenceId, latestId ?? string.Empty, options.Metadata[CheckoutRequestKey])}",
        };
        CheckoutSession? session;
        try
        {
            session = await ReadAsync(() => services.CheckoutSessions.CreateAsync(options, requestOptions, cancellationToken));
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

        return session is { Id: { Length: > 0 } id, Url: { Length: > 0 } url, Status: OpenSession, Mode: "subscription" }
            && session.CustomerId == options.Customer && session.ClientReferenceId == options.ClientReferenceId
            && Metadata(session.Metadata, CheckoutRequestKey) == options.Metadata[CheckoutRequestKey]
            && SessionExpiry(session) > timeProvider.GetUtcNow()
            ? new CheckoutSessionOpened(id, url, SessionExpiry(session))
            : new StripeApiFailure("Stripe did not return an open checkout session for this request.");
    }

    public async ValueTask<CreatePortalSessionOutcome> CreatePortalSessionAsync(
        string customerId,
        string userId,
        string returnUrl,
        CancellationToken cancellationToken)
    {
        if (_services is not { } services)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var standingTask = CustomerStandingAsync(services.Customers, customerId, userId, cancellationToken).AsTask();
        var sessionsTask = ListOpenSessionsAsync(customerId, cancellationToken).AsTask();
        var subsTask = ListAllAsync(customerId, static _ => ValueTask.CompletedTask, cancellationToken).AsTask();
        await Task.WhenAll(standingTask, sessionsTask, subsTask);

        switch (await standingTask)
        {
            case StripeCustomerGone:
                return new StripeCustomerGone();
            case CustomerShared:
                return new CustomerShared();
            case StripeApiFailure f:
                return f;
            case StripeCustomerUsable:
                break;
        }

        switch (await sessionsTask)
        {
            case SessionsListed open when open.Items.Any(session => HasForeignSessionOwner(session, userId)):
                return new CustomerShared();
            case StripeCustomerNotVisible:
                return new StripeCustomerGone();
            case StripeOwnerFailure refused:
                return new StripeApiFailure(refused.Reason);
            case StripeNotConfigured nc:
                return nc;
            case StripeApiFailure f:
                return f;
            case SessionsListed:
                break;
        }

        switch (await subsTask)
        {
            case ListComplete all when all.Items.Any(item => Standing(item.Subscription) is { UserId: { } owner } && owner != userId):
                return new CustomerShared();
            case StripeCustomerNotVisible:
                return new StripeCustomerGone();
            case StripeOwnerFailure refused:
                return new StripeApiFailure(refused.Reason);
            case StripeNotConfigured nc:
                return nc;
            case StripeApiFailure f:
                return f;
            case ListComplete:
                break;
        }

        var options = new PortalSessionCreateOptions
        {
            Customer = customerId,
            Configuration = config.Stripe.PortalConfigurationId,
            ReturnUrl = returnUrl,
        };
        Stripe.BillingPortal.Session? session;
        try
        {
            session = await ReadAsync(() => services.PortalSessions.CreateAsync(options, cancellationToken: cancellationToken));
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return new StripeCustomerGone();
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
        if (_services is not { } services)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        var service = services.Subscriptions;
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
            return await CustomerVisibleAsync(services.Client, customerId, cancellationToken)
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

    private static string CheckoutHash(params string[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields, ServerJson.Options)));

    private static Dictionary<string, string> BuildMetadata(string userId, string planSlug) =>
        new()
        {
            [UserIdMetadataKey] = userId,
            [PlanSlugMetadataKey] = planSlug,
        };

    private static string? Metadata(Dictionary<string, string>? metadata, string key) =>
        metadata is not null && metadata.TryGetValue(key, out var value) && value is { Length: > 0 } ? value : null;

    private static string? NonEmpty(string? value) =>
        value is { Length: > 0 } ? value : null;
}
