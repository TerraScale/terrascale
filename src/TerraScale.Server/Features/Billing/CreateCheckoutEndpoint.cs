using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class CreateCheckoutEndpoint(RequestAuth auth, BillingStore billingStore, StripeAdapter stripe)
    : Endpoint<CreateCheckoutRequest, IResult>
{
    public override void Configure()
    {
        Post("/billing/checkout");
        AuthenticateInHandler();
        Tags("Billing");
        Produces<CheckoutSessionResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreateCheckoutRequest request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await ValidateAsync(user, request, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> ValidateAsync(AuthenticatedUser user, CreateCheckoutRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanSlug))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "planSlug is required.");
        }
        if (!BillingUrls.IsAbsoluteHttpUrl(request.SuccessUrl))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "successUrl must be an absolute https URL (http is allowed only for localhost, 127.0.0.1 or [::1]).");
        }
        if (!BillingUrls.IsAbsoluteHttpUrl(request.CancelUrl))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "cancelUrl must be an absolute https URL (http is allowed only for localhost, 127.0.0.1 or [::1]).");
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
        var subscription = await billingStore.GetOrCreateSubscriptionAsync(user.UserId, cancellationToken);
        return subscription switch
        {
            SubscriptionInfo info => await EnsureCustomerAsync(user, request, plan, priceId, info, cancellationToken),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> EnsureCustomerAsync(
        AuthenticatedUser user,
        CreateCheckoutRequest request,
        PlanInfo plan,
        string priceId,
        SubscriptionInfo subscription,
        CancellationToken cancellationToken)
    {
        var customer = await stripe.EnsureCustomerAsync(user.Email, user.Name, user.UserId, subscription.StripeCustomerId, cancellationToken);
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
