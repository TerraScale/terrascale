using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class DeleteMeEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    BillingStore billingStore,
    StripeAdapter stripe,
    ILogger<DeleteMeEndpoint> logger)
    : EndpointWithoutRequest<IResult>
{
    private readonly record struct SweepPlanned(IReadOnlyList<LiveSubscription> Cancel);

    private readonly record struct SweepRefused(IResult Result);

    private readonly union SweepOutcome(SweepPlanned, SweepRefused);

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
            AccountBilling account => await SweepThenDeleteAsync(user, account, cancellationToken),
            BillingNotFound => await DeleteAsync(user, cancellationToken),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> SweepThenDeleteAsync(AuthenticatedUser user, AccountBilling account, CancellationToken cancellationToken)
    {
        var customers = account.LiveSubscriptions
            .Select(static live => live.CustomerId)
            .Append(account.Subscription.StripeCustomerId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var cancel = new SweepPlanned(account.LiveSubscriptions);
        foreach (var customer in customers)
        {
            var swept = await SweepCustomerAsync(user.UserId, customer, cancel, cancellationToken);
            if (swept is SweepRefused refused)
            {
                return refused.Result;
            }

            cancel = swept switch
            {
                SweepPlanned planned => planned,
                SweepRefused => cancel,
            };
        }

        return await CancelThenDeleteAsync(user, cancel.Cancel, Guid.NewGuid().ToString("N"), 0, cancellationToken);
    }

    private async ValueTask<SweepOutcome> SweepCustomerAsync(string userId, string customerId, SweepPlanned planned, CancellationToken cancellationToken)
    {
        var listed = await stripe.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return listed switch
        {
            StripeSubscriptionsListed page => await AttributeAsync(userId, customerId, page.Items, planned, cancellationToken),
            StripeNotConfigured => new SweepRefused(planned.Cancel.Count > 0
                ? ActiveSubscription()
                : RequestAuth.ErrorResult(
                    StatusCodes.Status503ServiceUnavailable,
                    "billing_not_configured",
                    "Stripe billing is not configured on this server, so the subscriptions of this account's Stripe customer cannot be checked. The account is kept.")),
            StripeOwnerFailure refused => new SweepRefused(RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", refused.Reason)),
            StripeApiFailure f => new SweepRefused(RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", f.Message)),
        };
    }

    private async ValueTask<SweepOutcome> AttributeAsync(
        string userId,
        string customerId,
        IReadOnlyList<StripeSubscriptionAnswer> listed,
        SweepPlanned planned,
        CancellationToken cancellationToken)
    {
        var ended = listed.Where(static answer => Ended(answer.Status)).Select(static answer => answer.SubscriptionId).ToHashSet(StringComparer.Ordinal);
        var known = planned.Cancel.Select(static live => live.SubscriptionId).ToHashSet(StringComparer.Ordinal);
        var open = listed.Where(answer => !Ended(answer.Status) && !known.Contains(answer.SubscriptionId)).ToArray();
        var mine = open.Where(answer => answer.UserId == userId).Select(answer => new LiveSubscription(answer.SubscriptionId, customerId));
        var kept = planned.Cancel.Where(live => !ended.Contains(live.SubscriptionId));
        var unclaimed = open.Where(static answer => answer.UserId is null).ToArray();
        if (unclaimed.Length == 0)
        {
            return new SweepPlanned([.. kept, .. mine]);
        }

        var carriers = await billingStore.CustomerCarriersAsync(userId, customerId, cancellationToken);
        return carriers switch
        {
            CustomerSoleCarrier => new SweepPlanned([.. kept, .. mine, .. unclaimed.Select(answer => new LiveSubscription(answer.SubscriptionId, customerId))]),
            CustomerShared => LeaveUnattributed(userId, customerId, unclaimed, [.. kept, .. mine]),
            BillingStorageError s => new SweepRefused(RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message)),
        };
    }

    private SweepPlanned LeaveUnattributed(string userId, string customerId, StripeSubscriptionAnswer[] unclaimed, IReadOnlyList<LiveSubscription> cancel)
    {
        foreach (var answer in unclaimed)
        {
            LogUnattributed(logger, userId, answer.SubscriptionId, customerId);
        }

        return new SweepPlanned(cancel);
    }

    private static bool Ended(string status) =>
        status is "canceled" or "incomplete_expired";

    private static IResult ActiveSubscription() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            "subscription_active",
            "Cancel your active subscription before deleting your account.");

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
            StripeNotConfigured => ActiveSubscription(),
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

    [LoggerMessage(EventId = 7637, Level = LogLevel.Error, Message = "Account {UserId} is being deleted while Stripe subscription {SubscriptionId} on customer {CustomerId} stays open: it carries no userId metadata and another account also carries that customer, so it was not cancelled. Cancel or attribute it in Stripe")]
    private static partial void LogUnattributed(ILogger logger, string userId, string subscriptionId, string customerId);
}
