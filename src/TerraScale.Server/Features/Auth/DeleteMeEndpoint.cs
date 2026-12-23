using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects.Transfers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class DeleteMeEndpoint(
    RequestAuth auth,
    AccountStepUp stepUp,
    TimeProvider timeProvider,
    SystemStore systemStore,
    BillingStore billingStore,
    StripeAdapter stripe,
    AuthLedger ledger,
    DeletedAccounts deletedAccounts,
    ProjectTeamStore team,
    MemberCredentialOffboarding offboarding,
    ProjectRouter projects,
    ILogger<DeleteMeEndpoint> logger)
    : Endpoint<AccountStepUpRequest, IResult>
{
    private readonly record struct SweepPlanned(IReadOnlyList<LiveSubscription> Cancel);

    private readonly record struct SweepRefused(IResult Result);

    private readonly union SweepOutcome(SweepPlanned, SweepRefused);

    private const string BillingUnreadable = "the billing of the account could not be read from storage";
    private const string ExternalSubscription = "the account has a recurring subscription that must be cancelled through its provider";
    private const string NotConfiguredWithLive = "the account has live subscriptions and Stripe billing is not configured";
    private const string NotConfigured = "Stripe billing is not configured, so the subscriptions of the account's Stripe customer cannot be checked";
    private const string ListUnusable = "Stripe did not give a usable list of the subscriptions of the account's Stripe customer";
    private const string SessionsUnusable = "Stripe did not give a usable list of the open checkout sessions of the account's Stripe customer";
    private const string SessionsUnconfirmed = "Stripe did not confirm that an open checkout session of the account was closed";
    private const string CustomersUnreadable = "the Stripe customers the account ever carried could not be read from storage";
    private const string CarriersUnreadable = "the other accounts carrying the account's Stripe customer could not be read from storage";
    private const string CancelUnconfirmed = "Stripe did not confirm that a live subscription of the account ended";
    private const string PlatformOwner = "the account owns the platform";
    private const string DatabaseBusy = "the database was busy";
    private const string OffboardingFailed = "the account's memberships in other teams' projects could not be offboarded";
    private const string DeleteFailed = "the account could not be deleted from storage";
    private const string TransfersOpen = "the account's open project transfers could not be closed";

    public override void Configure()
    {
        Delete("/auth/me");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Delete account");
        Description("Permanently deletes the signed-in user's account and clears the session cookie. The optional JSON body is {\"password\": string?, \"code\": string?}. " + AccountStepUpHttp.Summary);
        Produces<AccountDeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(AccountStepUpRequest request, CancellationToken cancellationToken) =>
        AccountStepUpHttp.WithStepUpAsync(auth, stepUp, timeProvider, HttpContext, request, user => SettleBillingAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> SettleBillingAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        await using var checkoutGate = await billingStore.AcquireCustomerGateAsync(user.UserId, cancellationToken);
        return await systemStore.CheckAccountDeletionAsync(user.UserId, cancellationToken) switch
        {
            SystemStore.AccountDeletionAllowed => await CloseTransfersAsync(user, commit: false, cancellationToken) switch
            {
                { } refused => Refuse(user.UserId, TransfersOpen, ProjectRouter.ToResult(HttpContext, refused)),
                null => await ReadBillingAsync(user, cancellationToken),
            },
            SystemConflict conflict => ProtectedOwner(user.UserId, conflict),
            SystemStorageError failure => Refuse(user.UserId, DeleteFailed, AccountAccess.StorageFailure(failure)),
        };
    }

    private async ValueTask<ProjectAuthorityReply?> CloseTransfersAsync(AuthenticatedUser user, bool commit, CancellationToken cancellationToken)
    {
        var reply = await projects.RunAsync(
            new ProjectAuthorityCommand(
                ProjectAuthorityKinds.CloseAccount,
                string.Empty,
                user.UserId,
                user.Email,
                Payload: JsonSerializer.SerializeToElement(new AccountClosePayload(commit), ServerJson.Options)),
            cancellationToken);
        return reply.Status == StatusCodes.Status200OK ? null : reply;
    }

    private async ValueTask<IResult> ReadBillingAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var billing = await billingStore.ReadAccountBillingAsync(user.UserId, cancellationToken);
        return billing switch
        {
            AccountBilling account => await SweepEveryCustomerAsync(user, account, cancellationToken),
            BillingNotFound => await DeleteUnderAccountGateAsync(user, cancellationToken),
            BillingStorageError s => Refuse(user.UserId, BillingUnreadable, RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message)),
        };
    }

    private async ValueTask<IResult> DeleteUnderAccountGateAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        await using var accountGate = await billingStore.AcquireAccountGateAsync(user.UserId, cancellationToken);
        return await CommitDeletionAsync(user, null, [], cancellationToken);
    }

    private async ValueTask<IResult> SweepEveryCustomerAsync(AuthenticatedUser user, AccountBilling account, CancellationToken cancellationToken)
    {
        await using var accountGate = await billingStore.AcquireAccountGateAsync(user.UserId, cancellationToken);
        if (account.LiveSubscriptions.Any(static live => !PaymentProviderIds.IsStripeSubscription(live.SubscriptionId)
            && !PaymentProviderIds.IsPrepaidProvider(PaymentProviderIds.ProviderOfSubscription(live.SubscriptionId))))
        {
            return Refuse(user.UserId, ExternalSubscription, ActiveSubscription());
        }

        var subscriptions = account.LiveSubscriptions.Where(static live => PaymentProviderIds.IsStripeSubscription(live.SubscriptionId)).ToArray();
        var carried = await billingStore.AccountCustomersAsync(user.UserId, null, cancellationToken);
        return carried switch
        {
            AccountCustomers known => await SweepThenDeleteAsync(user, account, Customers(account, known.CustomerIds), 0, new SweepPlanned(subscriptions), cancellationToken),
            BillingStorageError s => Refuse(user.UserId, CustomersUnreadable, RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message)),
        };
    }

    private static string[] Customers(AccountBilling account, IReadOnlyList<string> carried) =>
        account.LiveSubscriptions
            .Select(static live => live.CustomerId)
            .Append(account.Subscription.StripeCustomerId)
            .Concat(carried)
            .OfType<string>()
            .Where(PaymentProviderIds.IsStripeCustomer)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private async ValueTask<IResult> SweepThenDeleteAsync(
        AuthenticatedUser user,
        AccountBilling account,
        string[] customers,
        int next,
        SweepPlanned planned,
        CancellationToken cancellationToken) =>
        next >= customers.Length
            ? await CommitDeletionAsync(user, account, planned.Cancel, cancellationToken)
            : (await SweepCustomerAsync(user.UserId, customers[next], planned, cancellationToken)) switch
            {
                SweepPlanned swept => await SweepThenDeleteAsync(user, account, customers, next + 1, swept, cancellationToken),
                SweepRefused refused => refused.Result,
            };

    private async ValueTask<SweepOutcome> SweepCustomerAsync(string userId, string customerId, SweepPlanned planned, CancellationToken cancellationToken)
    {
        var carriers = await billingStore.CustomerCarriersAsync(userId, customerId, cancellationToken);
        return carriers switch
        {
            CustomerSoleCarrier => await ExpireThenListAsync(userId, customerId, true, planned, cancellationToken),
            CustomerShared => await ExpireThenListAsync(userId, customerId, false, planned, cancellationToken),
            BillingStorageError s => new SweepRefused(Refuse(userId, CarriersUnreadable, RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message))),
        };
    }

    private async ValueTask<SweepOutcome> ExpireThenListAsync(string userId, string customerId, bool soleCarrier, SweepPlanned planned, CancellationToken cancellationToken)
    {
        var expired = await stripe.ExpireOpenCheckoutSessionsAsync(customerId, userId, soleCarrier, cancellationToken);
        return expired switch
        {
            CheckoutSessionsExpired done => await ListAsync(userId, customerId, soleCarrier, LeftSessions(userId, customerId, done, planned), cancellationToken),
            StripeCustomerNotVisible => planned,
            StripeNotConfigured => NotConfiguredRefusal(userId, planned),
            StripeOwnerFailure refused => new SweepRefused(Refuse(userId, SessionsUnusable, RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", refused.Reason))),
            StripeApiFailure f => new SweepRefused(Refuse(userId, SessionsUnconfirmed, RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", f.Message))),
        };
    }

    private SweepPlanned LeftSessions(string userId, string customerId, CheckoutSessionsExpired done, SweepPlanned planned)
    {
        foreach (var sessionId in done.LeftUnlabelled)
        {
            LogSessionLeft(logger, userId, sessionId, customerId);
        }

        return planned;
    }

    private SweepRefused NotConfiguredRefusal(string userId, SweepPlanned planned) =>
        new(planned.Cancel.Count > 0
            ? Refuse(userId, NotConfiguredWithLive, ActiveSubscription())
            : Refuse(userId, NotConfigured, RequestAuth.ErrorResult(
                StatusCodes.Status503ServiceUnavailable,
                "billing_not_configured",
                "Stripe billing is not configured on this server, so the subscriptions of this account's Stripe customer cannot be checked. The account is kept.")));

    private async ValueTask<SweepOutcome> ListAsync(string userId, string customerId, bool soleCarrier, SweepPlanned planned, CancellationToken cancellationToken)
    {
        var listed = await stripe.ListSubscriptionsBeforeDeletionAsync(customerId, cancellationToken);
        return listed switch
        {
            StripeCustomerSubscriptions found => Attribute(userId, customerId, soleCarrier, found.Items, planned),
            StripeCustomerNotVisible => planned,
            StripeNotConfigured => NotConfiguredRefusal(userId, planned),
            StripeOwnerFailure refused => new SweepRefused(Refuse(userId, ListUnusable, RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", refused.Reason))),
            StripeApiFailure f => new SweepRefused(Refuse(userId, ListUnusable, RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", f.Message))),
        };
    }

    private SweepPlanned Attribute(
        string userId,
        string customerId,
        bool soleCarrier,
        IReadOnlyList<StripeCustomerSubscription> listed,
        SweepPlanned planned)
    {
        var ended = listed.Where(static item => item.Ended).Select(static item => item.SubscriptionId).ToHashSet(StringComparer.Ordinal);
        var foreign = listed.Where(item => !item.Ended && item.UserId is { } owner && owner != userId).Select(static item => item.SubscriptionId).ToHashSet(StringComparer.Ordinal);
        var kept = planned.Cancel.Where(live => !ended.Contains(live.SubscriptionId) && !foreign.Contains(live.SubscriptionId)).ToArray();
        var known = kept.Select(static live => live.SubscriptionId).ToHashSet(StringComparer.Ordinal);
        var open = listed.Where(item => !item.Ended && !known.Contains(item.SubscriptionId)).ToArray();
        var mine = open.Where(item => item.UserId == userId).Select(item => new LiveSubscription(item.SubscriptionId, customerId));
        foreach (var unknown in open.Where(item => !item.Recognized && item.UserId != userId))
        {
            LogUnrecognizedLeft(logger, userId, unknown.SubscriptionId, customerId);
        }

        foreach (var other in open.Where(item => item.Recognized && item.UserId is { } owner && owner != userId))
        {
            LogOtherAccountLeft(logger, userId, other.SubscriptionId, customerId, other.UserId!);
        }

        var unclaimed = open.Where(static item => item.Recognized && item.UserId is null).ToArray();
        return soleCarrier
            ? new SweepPlanned([.. kept, .. mine, .. unclaimed.Select(item => new LiveSubscription(item.SubscriptionId, customerId))])
            : LeaveUnattributed(userId, customerId, unclaimed, [.. kept, .. mine]);
    }

    private SweepPlanned LeaveUnattributed(string userId, string customerId, StripeCustomerSubscription[] unclaimed, IReadOnlyList<LiveSubscription> cancel)
    {
        foreach (var item in unclaimed)
        {
            LogUnattributed(logger, userId, item.SubscriptionId, customerId);
        }

        return new SweepPlanned(cancel);
    }

    private IResult Refuse(string userId, string reason, IResult result)
    {
        LogDeletionRefused(logger, userId, reason);
        return result;
    }

    private static IResult ActiveSubscription() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            "subscription_active",
            "Cancel your active subscription before deleting your account.");

    private ValueTask<IResult> CommitDeletionAsync(
        AuthenticatedUser user,
        AccountBilling? account,
        IReadOnlyList<LiveSubscription> subscriptions,
        CancellationToken cancellationToken) =>
        CancelThenDeleteAsync(user, account, subscriptions, Guid.NewGuid().ToString("N"), 0, cancelledAny: false, cancellationToken);

    private async ValueTask<IResult> CancelThenDeleteAsync(
        AuthenticatedUser user,
        AccountBilling? account,
        IReadOnlyList<LiveSubscription> subscriptions,
        string attemptId,
        int next,
        bool cancelledAny,
        CancellationToken cancellationToken)
    {
        if (next >= subscriptions.Count)
        {
            return await OffboardThenDeleteAsync(user, account, cancelledAny, cancellationToken);
        }

        var live = subscriptions[next];
        var customerId = PaymentProviderIds.IsStripeCustomer(live.CustomerId) ? live.CustomerId : null;
        var cancelled = await stripe.CancelSubscriptionAsync(live.SubscriptionId, customerId, attemptId, cancellationToken);
        return cancelled switch
        {
            SubscriptionCancelled done => await CancelledThenNextAsync(user, account, subscriptions, attemptId, next, done, cancellationToken),
            StripeNotConfigured => Refuse(user.UserId, NotConfiguredWithLive, ActiveSubscription()),
            StripeApiFailure f => Refuse(user.UserId, CancelUnconfirmed, RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", f.Message)),
        };
    }

    private async ValueTask<IResult> CancelledThenNextAsync(
        AuthenticatedUser user,
        AccountBilling? account,
        IReadOnlyList<LiveSubscription> subscriptions,
        string attemptId,
        int next,
        SubscriptionCancelled done,
        CancellationToken cancellationToken)
    {
        LogCancelled(logger, user.UserId, done.SubscriptionId, subscriptions[next].CustomerId ?? "none", done.Status);
        return await CancelThenDeleteAsync(user, account, subscriptions, attemptId, next + 1, cancelledAny: true, cancellationToken);
    }

    private async ValueTask<IResult> OffboardThenDeleteAsync(
        AuthenticatedUser user,
        AccountBilling? account,
        bool cancelledAny,
        CancellationToken cancellationToken)
    {
        if (await OffboardMembershipsAsync(user.UserId, cancellationToken) is { } failure)
        {
            if (!cancelledAny)
            {
                return Refuse(user.UserId, OffboardingFailed, AccountAccess.StorageFailure(failure));
            }

            LogOffboardingFailed(logger, user.UserId, failure.Message);
        }

        if (await CloseTransfersAsync(user, commit: true, cancellationToken) is { } open)
        {
            if (!cancelledAny)
            {
                return Refuse(user.UserId, TransfersOpen, ProjectRouter.ToResult(HttpContext, open));
            }

            LogTransfersLeft(logger, user.UserId, open.Code ?? "error");
        }

        if (account is { Subscription.SupportsMeteredUsage: true })
        {
            await billingStore.ReviewAccountDeletionUsageAsync(account, cancellationToken);
        }

        return await DeleteAsync(user, cancelledAny, cancellationToken);
    }

    private async ValueTask<SystemStorageError?> OffboardMembershipsAsync(string userId, CancellationToken cancellationToken)
    {
        var listed = await team.ListMembershipsForUserAsync(userId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectMembership> memberships => await OffboardMembershipsAsync(memberships, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<SystemStorageError?> OffboardMembershipsAsync(IReadOnlyList<ProjectMembership> memberships, CancellationToken cancellationToken)
    {
        foreach (var membership in memberships)
        {
            if (await OffboardMembershipAsync(membership, cancellationToken) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    private async ValueTask<SystemStorageError?> OffboardMembershipAsync(ProjectMembership membership, CancellationToken cancellationToken)
    {
        var found = await offboarding.FindAsync(membership.ProjectId, membership.UserId, cancellationToken);
        return found switch
        {
            MemberCredentials credentials => await offboarding.CommitAsync(HttpContext, membership, credentials, [], cancellationToken) switch
            {
                MemberOffboardingApplied => null,
                OffboardingDeferred => await OffboardSequentiallyAsync(membership, credentials, cancellationToken),
                SystemStorageError failure => failure,
            },
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<SystemStorageError?> OffboardSequentiallyAsync(
        ProjectMembership membership,
        MemberCredentials credentials,
        CancellationToken cancellationToken)
    {
        var removed = await team.RemoveAsync(membership, [], cancellationToken);
        return removed switch
        {
            bool or SystemNotFound => await offboarding.RevokeAsync(HttpContext, membership.ProjectId, membership.UserId, credentials, cancellationToken) switch
            {
                MemberOffboardingApplied => null,
                SystemStorageError failure => failure,
            },
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<IResult> DeleteAsync(AuthenticatedUser user, bool cancelledAny, CancellationToken cancellationToken)
    {
        var deleted = await systemStore.DeleteAccountAsync(user.UserId, cancellationToken);
        return deleted switch
        {
            AccountDeletedResponse response => Deleted(response),
            UserNotFound => cancelledAny ? Deleted(new AccountDeletedResponse(user.UserId, 0)) : AccountAccess.UserGone(),
            SystemConflict conflict => ProtectedOwner(user.UserId, conflict),
            SystemBusy busy => await TombstoneAsync(
                user,
                DatabaseBusy,
                busy.Message,
                RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "database_busy", busy.Message),
                cancellationToken),
            SystemStorageError s when cancelledAny => await TombstoneAsync(
                user,
                DeleteFailed,
                s.Message,
                AccountAccess.StorageFailure(s),
                cancellationToken),
            SystemStorageError s => Refuse(user.UserId, DeleteFailed, AccountAccess.StorageFailure(s)),
        };
    }

    private async ValueTask<IResult> TombstoneAsync(
        AuthenticatedUser user,
        string reason,
        string detail,
        IResult fallback,
        CancellationToken cancellationToken)
    {
        if (await ledger.WriteAsync([ledger.RecordDeletion(user.UserId)], cancellationToken) is { } failure)
        {
            LogTombstoneFailed(logger, user.UserId, failure.Message);
            return Refuse(user.UserId, reason, fallback);
        }

        deletedAccounts.Sweep(new EraseDeletedAccount(user.UserId));
        LogDeletionDeferred(logger, user.UserId, detail);
        return Deleted(new AccountDeletedResponse(user.UserId, 0));
    }

    private IResult ProtectedOwner(string userId, SystemConflict conflict) =>
        Refuse(userId, PlatformOwner, RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "platform_owner_protected", conflict.Message));

    private IResult Deleted(AccountDeletedResponse response)
    {
        AuthHttp.DeleteSessionCookie(HttpContext);
        return Results.Json(response, ServerJson.Options);
    }

    [LoggerMessage(EventId = 7637, Level = LogLevel.Error, Message = "Account {UserId} is being deleted while Stripe subscription {SubscriptionId} on customer {CustomerId} stays open: it carries no userId metadata and another account also carries that customer, so it was not cancelled. Cancel or attribute it in Stripe")]
    private static partial void LogUnattributed(ILogger logger, string userId, string subscriptionId, string customerId);

    [LoggerMessage(EventId = 7639, Level = LogLevel.Error, Message = "Account {UserId} is being deleted while Stripe subscription {SubscriptionId} on customer {CustomerId} stays open: its status is not one this release knows and it does not carry this account's userId, so it was not cancelled. Cancel or attribute it in Stripe")]
    private static partial void LogUnrecognizedLeft(ILogger logger, string userId, string subscriptionId, string customerId);

    [LoggerMessage(EventId = 7697, Level = LogLevel.Error, Message = "Account {UserId} is being deleted while Stripe subscription {SubscriptionId} on its customer {CustomerId} stays open: it carries the userId of account {OtherUserId}, so it was not cancelled and that account's subscription keeps charging this customer. Move or cancel it in Stripe")]
    private static partial void LogOtherAccountLeft(ILogger logger, string userId, string subscriptionId, string customerId, string otherUserId);

    [LoggerMessage(EventId = 7698, Level = LogLevel.Error, Message = "Account {UserId} is being deleted while checkout session {SessionId} on customer {CustomerId} stays open: it carries no userId and another account also carries that customer, so it was not expired. Expire it in Stripe")]
    private static partial void LogSessionLeft(ILogger logger, string userId, string sessionId, string customerId);

    [LoggerMessage(EventId = 7699, Level = LogLevel.Information, Message = "Deletion of account {UserId} cancelled Stripe subscription {SubscriptionId} on customer {CustomerId} (Stripe status now {Status}) because the account is being deleted")]
    private static partial void LogCancelled(ILogger logger, string userId, string subscriptionId, string customerId, string status);

    [LoggerMessage(EventId = 7690, Level = LogLevel.Error, Message = "Deletion of account {UserId} was refused and the account is kept: {Reason}")]
    private static partial void LogDeletionRefused(ILogger logger, string userId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {UserId} deletion tombstoned and queued for background erasure after storage deferred: {Detail}")]
    private static partial void LogDeletionDeferred(ILogger logger, string userId, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Account {UserId} deletion could not record its ledger tombstone: {Detail}")]
    private static partial void LogTombstoneFailed(ILogger logger, string userId, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {UserId} deletion could not close its open project transfers after Stripe cancellation ({Code}); the switch cancels them once the account is gone")]
    private static partial void LogTransfersLeft(ILogger logger, string userId, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "Account {UserId} deletion could not offboard team credentials after Stripe cancellation: {Detail}")]
    private static partial void LogOffboardingFailed(ILogger logger, string userId, string detail);
}
