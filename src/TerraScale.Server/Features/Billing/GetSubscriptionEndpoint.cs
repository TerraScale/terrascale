using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class GetSubscriptionEndpoint(RequestAuth auth, BillingStore billingStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/billing/subscription");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Get subscription");
        Description("Returns the signed-in user's current plan and subscription status. Requires a user session.");
        Produces<SubscriptionInfo>(StatusCodes.Status200OK);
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
        var subscription = await billingStore.GetOrCreateSubscriptionAsync(userId, cancellationToken);
        return subscription switch
        {
            SubscriptionInfo info => Results.Json(info, ServerJson.Options),
            BillingNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "user_not_found", nf.Message),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
