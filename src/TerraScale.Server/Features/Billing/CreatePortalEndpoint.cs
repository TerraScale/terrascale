using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class CreatePortalEndpoint(
    RequestAuth auth,
    BillingStore billingStore,
    StripeAdapter stripe,
    PlatformPaymentProviders providers,
    ServerConfig config)
    : Endpoint<CreatePortalRequest, IResult>
{
    public override void Configure()
    {
        Post("/billing/portal");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Create billing portal session");
        Description("Returns a Stripe or Polar customer portal URL for managing the subscription. Requires a user session.");
        Produces<PortalSessionResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreatePortalRequest request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await ValidateAsync(user.UserId, request, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> ValidateAsync(string userId, CreatePortalRequest request, CancellationToken cancellationToken)
    {
        if (request is null || !BillingUrls.IsAllowedRedirect(request.ReturnUrl, config))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"returnUrl {BillingUrls.RedirectRule}");
        }

        var billing = await billingStore.GetAccountBillingAsync(userId, provision: true, cancellationToken);
        return billing switch
        {
            AccountBilling { IsPlatformOwner: true } => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "portal_not_supported",
                "The platform owner account has unrestricted access without an external billing provider."),
            AccountBilling { SharedCustomer: true } => CheckoutGate.SharedCustomerError(),
            AccountBilling { Subscription: { Provider: PaymentProviderIds.Polar } sub } =>
                await CreatePolarSessionAsync(sub.StripeCustomerId, userId, cancellationToken),
            AccountBilling { Subscription.SupportsPortal: false } =>
                RequestAuth.ErrorResult(
                    StatusCodes.Status409Conflict,
                    "portal_not_supported",
                    "Prepaid Pix and Mercado Pago passes do not auto-renew and have no external billing portal."),
            AccountBilling { Subscription.StripeCustomerId: { Length: > 0 } customerId } when PaymentProviderIds.IsStripeCustomer(customerId) =>
                await CreateStripeSessionAsync(customerId, userId, request.ReturnUrl, cancellationToken),
            AccountBilling => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "no_billing_customer",
                "No billing portal customer is linked to this account. Start a checkout first."),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> CreateStripeSessionAsync(string customerId, string userId, string returnUrl, CancellationToken cancellationToken)
    {
        var session = await stripe.CreatePortalSessionAsync(customerId, userId, returnUrl, cancellationToken);
        return session switch
        {
            PortalSessionResponse created => Results.Json(created, ServerJson.Options),
            CustomerShared => CheckoutGate.SharedCustomerError(),
            StripeCustomerGone => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "no_billing_customer",
                "The Stripe customer linked to this account no longer exists. Start a new checkout to continue."),
            StripeNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            StripeApiFailure f => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "stripe_error", f.Message),
        };
    }

    private async ValueTask<IResult> CreatePolarSessionAsync(string? customerId, string userId, CancellationToken cancellationToken)
    {
        var session = await providers.CreatePolarPortalAsync(customerId, userId, cancellationToken);
        return session switch
        {
            PortalSessionResponse created => Results.Json(created, ServerJson.Options),
            ProviderNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            ProviderApiFailure f => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", f.Message),
        };
    }
}
