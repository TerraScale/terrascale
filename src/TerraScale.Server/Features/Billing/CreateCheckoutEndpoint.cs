using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class CreateCheckoutEndpoint(
    RequestAuth auth,
    FeatureGateStore features,
    CheckoutGate gate,
    BillingStore billingStore,
    StripeAdapter stripe,
    PlatformPaymentProviders providers,
    ServerConfig config)
    : Endpoint<CreateCheckoutRequest, IResult>
{
    public override void Configure()
    {
        Post("/billing/checkout");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Create checkout session");
        Description("Starts hosted checkout for a plan using Stripe, Polar, InfinitePay (Pix), or Mercado Pago and returns its URL. Requires a signed-in account with a verified email address.");
        Produces<CheckoutSessionResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreateCheckoutRequest request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await PlatformFeatures.RunAsync(
                features, PlatformFeatures.Checkout, user.UserId, () => RequireVerifiedEmailAsync(user, request, cancellationToken), cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> RequireVerifiedEmailAsync(AuthenticatedUser user, CreateCheckoutRequest request, CancellationToken cancellationToken)
    {
        var email = await gate.EmailAsync(user.UserId, cancellationToken);
        return email switch
        {
            CheckoutEmailVerified => await ValidateAsync(user, request, cancellationToken),
            CheckoutEmailUnverified => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                CheckoutGate.EmailUnverified,
                "Verify your email address before upgrading so billing receipts and payment alerts reach you."),
            UserNotFound => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Session user no longer exists."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ValidateAsync(AuthenticatedUser user, CreateCheckoutRequest request, CancellationToken cancellationToken)
    {
        if (request is null || request.PlanSlug is not { } planSlug || string.IsNullOrWhiteSpace(planSlug) || planSlug.Length > 64)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "planSlug is required.");
        }

        if (PaymentProviderIds.Normalize(request.Provider) is not { } provider)
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "validation_error",
                "provider must be stripe, polar, infinitepay, or mercadopago.");
        }

        if (!BillingUrls.IsAllowedRedirect(request.SuccessUrl, config))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"successUrl {BillingUrls.RedirectRule}");
        }

        if (!BillingUrls.IsAllowedRedirect(request.CancelUrl, config))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"cancelUrl {BillingUrls.RedirectRule}");
        }

        return await LoadPlanAsync(user, request, provider, cancellationToken);
    }

    private async ValueTask<IResult> LoadPlanAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        string provider,
        CancellationToken cancellationToken)
    {
        var plan = await billingStore.GetPlanBySlugAsync(request.PlanSlug.Trim(), cancellationToken);
        return plan switch
        {
            PlanInfo { Slug: "free" or "scale" or "enterprise" } => RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest, "plan_not_purchasable", "This plan is unavailable through self-service checkout."),
            PlanInfo info when provider == PaymentProviderIds.Stripe && info.Slug != "hobby" && info.StripePriceId is not { Length: > 0 } =>
                RequestAuth.ErrorResult(
                    StatusCodes.Status400BadRequest,
                    "plan_not_purchasable",
                    $"Plan '{info.Slug}' has no Stripe price configured."),
            PlanInfo info => await LoadSubscriptionAsync(user, request, provider, info, cancellationToken),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "plan_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> LoadSubscriptionAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        string provider,
        PlanInfo plan,
        CancellationToken cancellationToken)
    {
        await using var lease = await billingStore.AcquireCustomerGateAsync(user.UserId, cancellationToken);
        var billing = await billingStore.GetAccountBillingAsync(user.UserId, provision: true, cancellationToken);
        return billing switch
        {
            AccountBilling { IsPlatformOwner: true } => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                CheckoutGate.PlatformOwner,
                "The platform owner account already has unrestricted access without billing."),
            AccountBilling { SharedCustomer: true } => CheckoutGate.SharedCustomerError(),
            AccountBilling account when CheckoutGate.SubscriptionBlocks(account) => ExistingSubscription(),
            AccountBilling account when provider == PaymentProviderIds.Stripe =>
                await EnsureCustomerAsync(user, request, plan, account.Subscription, cancellationToken),
            AccountBilling => await CreateAlternativeCheckoutAsync(user, request, provider, plan, cancellationToken),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> CreateAlternativeCheckoutAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        string provider,
        PlanInfo plan,
        CancellationToken cancellationToken)
    {
        var outcome = provider switch
        {
            PaymentProviderIds.InfinitePay => await providers.CreateInfinitePayCheckoutAsync(user, plan, request, cancellationToken),
            PaymentProviderIds.MercadoPago => await providers.CreateMercadoPagoCheckoutAsync(user, plan, request, cancellationToken),
            PaymentProviderIds.Polar => await providers.CreatePolarCheckoutAsync(user, plan, request, cancellationToken),
            _ => new ProviderNotConfigured("Unsupported payment provider."),
        };
        return outcome switch
        {
            CheckoutSessionResponse session => Results.Json(session, ServerJson.Options),
            ProviderNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            ProviderPlanUnavailable unavailable => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "plan_not_purchasable", unavailable.Message),
            ProviderApiFailure failure => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", failure.Message),
            BillingStorageError storage => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", storage.Message),
        };
    }

    private async ValueTask<IResult> EnsureCustomerAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        PlanInfo plan,
        SubscriptionInfo subscription,
        CancellationToken cancellationToken)
    {
        var existingStripeCustomer = PaymentProviderIds.IsStripeCustomer(subscription.StripeCustomerId)
            ? subscription.StripeCustomerId
            : null;
        if (existingStripeCustomer is { Length: > 0 })
        {
            var fast = await stripe.CreateCheckoutForExistingCustomerAsync(
                existingStripeCustomer,
                user.UserId,
                plan,
                request.SuccessUrl,
                request.CancelUrl,
                cancellationToken);
            switch (fast)
            {
                case CheckoutSessionOpened opened:
                    return await RecordSessionAsync(user.UserId, existingStripeCustomer, opened, cancellationToken);
                case StripeSubscriptionExists:
                    return ExistingSubscription();
                case CustomerShared:
                    return CheckoutGate.SharedCustomerError();
                case StripeNotConfigured nc:
                    return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message);
                case StripeApiFailure f:
                    return RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "stripe_error", f.Message);
                case StripeCustomerGone:
                    break;
            }
        }

        var name = user.Name.Trim() is { Length: > 0 } trimmed ? trimmed : user.Email;
        var customer = await stripe.EnsureCustomerAsync(user.Email, name, user.UserId, existingStripeCustomer, cancellationToken);
        return customer switch
        {
            StripeCustomerReady ready when ready.ReplacedCustomerId is null && ready.CustomerId == existingStripeCustomer =>
                await CreateSessionAsync(user.UserId, request, plan, ready.CustomerId, cancellationToken),
            StripeCustomerReady ready => await PersistCustomerAsync(user, request, plan, ready, cancellationToken),
            CustomerShared => CheckoutGate.SharedCustomerError(),
            StripeNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            StripeApiFailure f => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "stripe_error", f.Message),
        };
    }

    private async ValueTask<IResult> PersistCustomerAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        PlanInfo plan,
        StripeCustomerReady customer,
        CancellationToken cancellationToken)
    {
        var stored = await billingStore.SetStripeCustomerIdAsync(user.UserId, customer.CustomerId, customer.ReplacedCustomerId, cancellationToken);
        return stored switch
        {
            CustomerLinked linked when linked.Subscription.StripeCustomerId == customer.CustomerId =>
                await CreateSessionAsync(user.UserId, request, plan, customer.CustomerId, cancellationToken),
            CustomerLinked => CheckoutGate.SharedCustomerError(),
            CustomerCarriedElsewhere => CheckoutGate.SharedCustomerError(),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> CreateSessionAsync(
        string userId,
        CreateCheckoutRequest request,
        PlanInfo plan,
        string customerId,
        CancellationToken cancellationToken)
    {
        var session = await stripe.CreateCheckoutSessionAsync(
            customerId,
            userId,
            plan,
            request.SuccessUrl,
            request.CancelUrl,
            cancellationToken);
        return session switch
        {
            StripeSubscriptionExists => ExistingSubscription(),
            CustomerShared => CheckoutGate.SharedCustomerError(),
            CheckoutSessionOpened opened => await RecordSessionAsync(userId, customerId, opened, cancellationToken),
            StripeNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            StripeApiFailure f => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "stripe_error", f.Message),
        };
    }

    private static IResult ExistingSubscription() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            CheckoutGate.SubscriptionExists,
            "This account already has an active or pending subscription. Manage or wait for it in Billing before starting another checkout.");

    private async ValueTask<IResult> RecordSessionAsync(string userId, string customerId, CheckoutSessionOpened opened, CancellationToken cancellationToken)
    {
        var recorded = await billingStore.RecordCheckoutOpenedAsync(userId, customerId, opened.SessionId, opened.ExpiresAt, cancellationToken);
        return recorded switch
        {
            CheckoutRecorded => Results.Json(new CheckoutSessionResponse(opened.SessionId, opened.Url, PaymentProviderIds.Stripe), ServerJson.Options),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
