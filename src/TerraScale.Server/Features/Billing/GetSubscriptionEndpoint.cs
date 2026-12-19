using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class GetSubscriptionEndpoint(RequestAuth auth, BillingStore billingStore, CheckoutGate gate) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/billing/subscription");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Get subscription");
        Description("Returns the signed-in user's current plan, the Stripe status of the subscription it shows (active, trialing, past_due, unpaid, paused or incomplete), and whether the account records block checkout. The checkoutBlockedReason can be subscription_exists, billing_customer_shared or email_unverified. Checkout also verifies the current subscription state with Stripe. Requires a user session.");
        Produces<SubscriptionResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await LoadAsync(user.UserId, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> LoadAsync(string userId, CancellationToken cancellationToken)
    {
        var billing = await billingStore.GetAccountBillingAsync(userId, provision: true, cancellationToken);
        return billing switch
        {
            AccountBilling account => await DescribeAsync(userId, account, cancellationToken),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> DescribeAsync(string userId, AccountBilling account, CancellationToken cancellationToken)
    {
        var email = await gate.EmailAsync(userId, cancellationToken);
        return email switch
        {
            CheckoutEmailVerified => Respond(account, CheckoutGate.BlockedReason(true, account)),
            CheckoutEmailUnverified => Respond(account, CheckoutGate.BlockedReason(false, account)),
            UserNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", $"User '{nf.UserId}' not found."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static IResult Respond(AccountBilling account, string? blockedReason)
    {
        var info = account.Subscription;
        return Results.Json(
            new SubscriptionResponse(
                info.Id,
                info.UserId,
                info.PlanSlug,
                info.PlanName,
                info.Status,
                info.StripeCustomerId,
                info.StripeSubscriptionId,
                info.CurrentPeriodEnd,
                info.CancelAtPeriodEnd,
                info.Limits,
                blockedReason is not null,
                blockedReason)
            {
                Provider = info.Provider,
                SupportsPortal = info.SupportsPortal,
                SupportsMeteredUsage = info.SupportsMeteredUsage,
            },
            ServerJson.Options);
    }
}
