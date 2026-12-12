using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class CreateCheckoutEndpoint(
    RequestAuth auth,
    FeatureGateStore features,
    CheckoutGate gate,
    BillingStore billingStore,
    StripeAdapter stripe,
    ServerConfig config)
    : Endpoint<CreateCheckoutRequest, IResult>
{
    public override void Configure()
    {
        Post("/billing/checkout");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Create checkout session");
        Description("Starts a Stripe Checkout session for a plan and returns its URL. Requires a user session. The account email must be verified first so receipts and payment alerts reach the user; only a non-production node without any mail transport skips the check.");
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
        if (!BillingUrls.IsAllowedRedirect(request.SuccessUrl, config))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"successUrl {BillingUrls.RedirectRule}");
        }
        if (!BillingUrls.IsAllowedRedirect(request.CancelUrl, config))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"cancelUrl {BillingUrls.RedirectRule}");
        }
        return await LoadPlanAsync(user, request, cancellationToken);
    }

    private async ValueTask<IResult> LoadPlanAsync(AuthenticatedUser user, CreateCheckoutRequest request, CancellationToken cancellationToken)
    {
        var plan = await billingStore.GetPlanBySlugAsync(request.PlanSlug.Trim(), cancellationToken);
        return plan switch
        {
            PlanInfo { Slug: "scale" or "enterprise" } => RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest, "plan_not_purchasable", "This plan is unavailable through self-service checkout."),
            PlanInfo info when info.Slug == "hobby" || info.StripePriceId is { Length: > 0 } => await LoadSubscriptionAsync(user, request, info, cancellationToken),
            PlanInfo info => RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "plan_not_purchasable",
                $"Plan '{info.Slug}' has no Stripe price configured."),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "plan_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> LoadSubscriptionAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        PlanInfo plan,
        CancellationToken cancellationToken)
    {
        await using var lease = await billingStore.AcquireCustomerGateAsync(user.UserId, cancellationToken);
        var billing = await billingStore.GetAccountBillingAsync(user.UserId, provision: true, cancellationToken);
        return billing switch
        {
            AccountBilling { SharedCustomer: true } => CheckoutGate.SharedCustomerError(),
            AccountBilling account when CheckoutGate.SubscriptionBlocks(account) => ExistingSubscription(),
            AccountBilling account => await EnsureCustomerAsync(user, request, plan, account.Subscription, cancellationToken),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> EnsureCustomerAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        PlanInfo plan,
        SubscriptionInfo subscription,
        CancellationToken cancellationToken)
    {
        var name = user.Name.Trim() is { Length: > 0 } trimmed ? trimmed : user.Email;
        var customer = await stripe.EnsureCustomerAsync(user.Email, name, user.UserId, subscription.StripeCustomerId, cancellationToken);
        return customer switch
        {
            StripeCustomerReady ready => await PersistCustomerAsync(user, request, plan, ready, cancellationToken),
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
            "This account already has a Stripe subscription that is active, in trial, unpaid, paused or waiting for its first payment. Use the billing portal to pay or change plans.");

    private async ValueTask<IResult> RecordSessionAsync(string userId, string customerId, CheckoutSessionOpened opened, CancellationToken cancellationToken)
    {
        var recorded = await billingStore.RecordCheckoutOpenedAsync(userId, customerId, opened.SessionId, opened.ExpiresAt, cancellationToken);
        return recorded switch
        {
            CheckoutRecorded => Results.Json(new CheckoutSessionResponse(opened.SessionId, opened.Url), ServerJson.Options),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
