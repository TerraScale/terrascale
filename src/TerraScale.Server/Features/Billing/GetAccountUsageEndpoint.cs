using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class GetAccountUsageEndpoint(RequestAuth auth, BillingStore billingStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/billing/usage");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Get account usage");
        Description("Returns the signed-in user's plan, limits and usage across owned projects. monthlyRequests sums database operations for the current UTC calendar month (yyyy-MM), including authorized Pro or metered Enterprise estimates for automatic Stripe invoicing. Only legacy Scale operation limits apply per project. Storage is shared across owned projects. On Pro, spendingCapsBlockedReason says why extra use cannot be authorized: usage_billing_off, payment_provider, payment_past_due, billing_customer_shared, multiple_subscriptions or subscription_inactive. Requires a user session.");
        Produces<AccountUsageResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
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
        var usage = await billingStore.GetAccountUsageAsync(userId, cancellationToken);
        return usage switch
        {
            AccountUsageResponse response => Results.Json(response, ServerJson.Options),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
