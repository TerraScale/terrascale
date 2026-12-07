using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Billing;

public sealed class CreateCheckoutEndpoint(
    RequestAuth auth,
    AuthStore authStore,
    BillingStore billingStore,
    StripeAdapter stripe,
    MailOutbox mailOutbox,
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
            AuthenticatedUser user => await RequireVerifiedEmailAsync(user, request, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> RequireVerifiedEmailAsync(AuthenticatedUser user, CreateCheckoutRequest request, CancellationToken cancellationToken)
    {
        if (!config.IsProduction && !mailOutbox.IsConfigured)
        {
            return await ValidateAsync(user, request, cancellationToken);
        }

        var claims = await authStore.GetUserClaimsAsync(user.UserId, cancellationToken);
        return claims switch
        {
            OidcUserClaims { EmailVerified: true } => await ValidateAsync(user, request, cancellationToken),
            OidcUserClaims => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "email_unverified",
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
            PlanInfo { StripePriceId: { Length: > 0 } priceId } info => await LoadSubscriptionAsync(user, request, info, priceId, cancellationToken),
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
        string priceId,
        CancellationToken cancellationToken)
    {
        await using var lease = await billingStore.AcquireCustomerGateAsync(user.UserId, cancellationToken);
        var subscription = await billingStore.GetOrCreateSubscriptionAsync(user.UserId, cancellationToken);
        return subscription switch
        {
            SubscriptionInfo info when HasLiveSubscription(info) => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "subscription_exists",
                "This account already has a Stripe subscription. Use the billing portal to change plans."),
            SubscriptionInfo info => await EnsureCustomerAsync(user, request, plan, priceId, info, cancellationToken),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static bool HasLiveSubscription(SubscriptionInfo info) =>
        info.StripeSubscriptionId is { Length: > 0 }
        && info.Status is "active" or "trialing" or "past_due";

    private async ValueTask<IResult> EnsureCustomerAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        PlanInfo plan,
        string priceId,
        SubscriptionInfo subscription,
        CancellationToken cancellationToken)
    {
        var name = user.Name.Trim() is { Length: > 0 } trimmed ? trimmed : user.Email;
        var customer = await stripe.EnsureCustomerAsync(user.Email, name, user.UserId, subscription.StripeCustomerId, cancellationToken);
        return customer switch
        {
            StripeCustomerReady ready => await PersistCustomerAsync(user, request, plan, priceId, ready.CustomerId, cancellationToken),
            StripeNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            StripeApiFailure f => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "stripe_error", f.Message),
        };
    }

    private async ValueTask<IResult> PersistCustomerAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        PlanInfo plan,
        string priceId,
        string customerId,
        CancellationToken cancellationToken)
    {
        var stored = await billingStore.SetStripeCustomerIdAsync(user.UserId, customerId, cancellationToken);
        return stored switch
        {
            SubscriptionInfo => await CreateSessionAsync(user.UserId, request, plan, priceId, customerId, cancellationToken),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> CreateSessionAsync(
        string userId,
        CreateCheckoutRequest request,
        PlanInfo plan,
        string priceId,
        string customerId,
        CancellationToken cancellationToken)
    {
        var session = await stripe.CreateCheckoutSessionAsync(
            customerId,
            userId,
            plan.Slug,
            priceId,
            request.SuccessUrl,
            request.CancelUrl,
            cancellationToken);
        return session switch
        {
            CheckoutSessionResponse created => Results.Json(created, ServerJson.Options),
            StripeNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            StripeApiFailure f => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "stripe_error", f.Message),
        };
    }
}
