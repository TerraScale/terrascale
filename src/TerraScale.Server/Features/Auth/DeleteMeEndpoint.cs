using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class DeleteMeEndpoint(RequestAuth auth, SystemStore systemStore, BillingStore billingStore, StripeAdapter stripe)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/auth/me");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Delete account");
        Description("Permanently deletes the signed-in user's account and clears the session cookie. Requires a user session.");
        Produces<AccountDeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => SettleBillingAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> SettleBillingAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var billing = await billingStore.ReadAccountBillingAsync(user.UserId, cancellationToken);
        return billing switch
        {
            AccountBilling account => await CancelThenDeleteAsync(user, account.LiveSubscriptions, Guid.NewGuid().ToString("N"), 0, cancellationToken),
            BillingNotFound => await DeleteAsync(user, cancellationToken),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> CancelThenDeleteAsync(
        AuthenticatedUser user,
        IReadOnlyList<LiveSubscription> subscriptions,
        string attemptId,
        int next,
        CancellationToken cancellationToken)
    {
        if (next >= subscriptions.Count)
        {
            return await DeleteAsync(user, cancellationToken);
        }

        var cancelled = await stripe.CancelSubscriptionAsync(subscriptions[next].SubscriptionId, subscriptions[next].CustomerId, attemptId, cancellationToken);
        return cancelled switch
        {
            SubscriptionCancelled => await CancelThenDeleteAsync(user, subscriptions, attemptId, next + 1, cancellationToken),
            StripeNotConfigured => RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "subscription_active",
                "Cancel your active subscription before deleting your account."),
            StripeApiFailure f => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", f.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var deleted = await systemStore.DeleteAccountAsync(user.UserId, cancellationToken);
        return deleted switch
        {
            AccountDeletedResponse response => Deleted(response),
            UserNotFound => AccountAccess.UserGone(),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "platform_owner_protected", c.Message),
            SystemBusy busy => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "database_busy", busy.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private IResult Deleted(AccountDeletedResponse response)
    {
        AuthHttp.DeleteSessionCookie(HttpContext);
        return Results.Json(response, ServerJson.Options);
    }
}
