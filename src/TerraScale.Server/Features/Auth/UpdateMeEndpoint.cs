using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class UpdateMeEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    BillingStore billingStore,
    StripeAdapter stripe,
    ILogger<UpdateMeEndpoint> logger) : Endpoint<UpdateProfileRequest, IResult>
{
    public override void Configure()
    {
        Patch("/auth/me");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Update current user");
        Description("Updates the signed-in user's profile and, when the account has a Stripe customer, mirrors the name and email to Stripe on a best-effort basis. Requires a user session.");
        Produces<UserInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(UpdateProfileRequest request, CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => UpdateAsync(user, request, cancellationToken), cancellationToken);

    private async ValueTask<IResult> UpdateAsync(AuthenticatedUser user, UpdateProfileRequest request, CancellationToken cancellationToken)
    {
        var updated = await systemStore.UpdateProfileAsync(user.UserId, request, cancellationToken);
        return updated switch
        {
            UserInfo info => await SyncedAsync(info, cancellationToken),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> SyncedAsync(UserInfo info, CancellationToken cancellationToken)
    {
        if (stripe.IsConfigured)
        {
            await SyncStripeCustomerAsync(info, cancellationToken);
        }

        return Results.Json(info, ServerJson.Options);
    }

    private async ValueTask SyncStripeCustomerAsync(UserInfo info, CancellationToken cancellationToken)
    {
        var subscription = await billingStore.GetSubscriptionAsync(info.Id, cancellationToken);
        var customerId = subscription switch
        {
            SubscriptionInfo { StripeCustomerId: { Length: > 0 } id } => id,
            SubscriptionInfo => null,
            BillingNotFound => null,
            BillingStorageError s => Skip(s.Message),
        };
        if (customerId is null)
        {
            return;
        }

        using var syncTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        syncTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var synced = await stripe.UpdateCustomerAsync(customerId, info.Email, info.Name, syncTimeout.Token);
            switch (synced)
            {
                case StripeCustomerReady:
                    break;
                case StripeNotConfigured:
                    break;
                case StripeApiFailure failure:
                    LogStripeSyncFailed(logger, failure.Message);
                    break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogStripeSyncFailed(logger, "Stripe customer sync timed out after 5 seconds.");
        }
    }

    private string? Skip(string reason)
    {
        LogStripeSyncFailed(logger, reason);
        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stripe customer profile sync failed after a profile update: {Reason}")]
    private static partial void LogStripeSyncFailed(ILogger logger, string reason);
}
