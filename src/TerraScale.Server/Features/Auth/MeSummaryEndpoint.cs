using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed record AccountSummaryResponse(
    UserInfo User,
    bool MfaEnabled,
    IReadOnlyList<string> LinkedProviders,
    string PlanSlug,
    string PlanName,
    string SubscriptionStatus,
    bool CancelAtPeriodEnd,
    DateTimeOffset? CurrentPeriodEnd,
    int OwnedProjects,
    int SharedProjects);

public sealed class MeSummaryEndpoint(
    RequestAuth auth,
    AuthStore authStore,
    MfaStore mfaStore,
    BillingStore billingStore,
    SystemStore systemStore,
    ProjectTeamStore team) : EndpointWithoutRequest<IResult>
{
    private sealed record SummarySubscription(string PlanSlug, string PlanName, string Status, bool CancelAtPeriodEnd, DateTimeOffset? CurrentPeriodEnd);

    private sealed record SummaryParts(UserInfo User, bool MfaEnabled, IReadOnlyList<string> LinkedProviders, SummarySubscription Subscription);

    public override void Configure()
    {
        Get("/auth/me/summary");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Get account summary");
        Description("Returns the signed-in user's profile, two-factor state, linked social providers, plan and subscription status, and the number of owned and shared projects in one call. Requires a user session.");
        Produces<AccountSummaryResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => LoadUserAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> LoadUserAsync(AuthenticatedUser caller, CancellationToken cancellationToken)
    {
        var userId = caller.UserId;
        var userTask = authStore.GetUserByIdAsync(userId, cancellationToken).AsTask();
        var mfaTask = mfaStore.IsEnabledAsync(userId, cancellationToken).AsTask();
        var identitiesTask = authStore.ListSocialIdentitiesAsync(userId, cancellationToken).AsTask();
        var subscriptionTask = billingStore.GetSubscriptionAsync(userId, cancellationToken).AsTask();
        var ownedTask = systemStore.CountOwnedProjectsAsync(userId, cancellationToken).AsTask();
        var membershipsTask = team.ListMembershipsForUserAsync(userId, cancellationToken).AsTask();
        await Task.WhenAll(userTask, mfaTask, identitiesTask, subscriptionTask, ownedTask, membershipsTask);

        var subscription = await subscriptionTask;
        var owned = await ownedTask;
        var memberships = await membershipsTask;
        return await userTask switch
        {
            UserInfo info => await mfaTask switch
            {
                SystemStorageError s => AccountAccess.StorageFailure(s),
                bool mfaEnabled => await identitiesTask switch
                {
                    SystemStorageError s => AccountAccess.StorageFailure(s),
                    IReadOnlyList<SocialIdentityInfo> items => subscription switch
                    {
                        BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
                        SubscriptionInfo sub => owned switch
                        {
                            SystemStorageError s => AccountAccess.StorageFailure(s),
                            int ownedProjects => BuildResult(
                                new SummaryParts(
                                    info,
                                    mfaEnabled,
                                    [.. items.Select(static item => item.Provider)],
                                    new SummarySubscription(sub.PlanSlug, sub.PlanName, sub.Status, sub.CancelAtPeriodEnd, sub.CurrentPeriodEnd)),
                                ownedProjects,
                                memberships),
                        },
                        BillingNotFound => owned switch
                        {
                            SystemStorageError s => AccountAccess.StorageFailure(s),
                            int ownedProjects => BuildResult(
                                new SummaryParts(
                                    info,
                                    mfaEnabled,
                                    [.. items.Select(static item => item.Provider)],
                                    new SummarySubscription("free", "Free", "active", false, null)),
                                ownedProjects,
                                memberships),
                        },
                    },
                },
            },
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private static IResult BuildResult(SummaryParts parts, int ownedProjects, UserMembershipsOutcome membershipsOutcome) =>
        membershipsOutcome switch
        {
            SystemStorageError s => AccountAccess.StorageFailure(s),
            IReadOnlyList<ProjectMembership> shared => Results.Json(
                new AccountSummaryResponse(
                    parts.User,
                    parts.MfaEnabled,
                    parts.LinkedProviders,
                    parts.Subscription.PlanSlug,
                    parts.Subscription.PlanName,
                    parts.Subscription.Status,
                    parts.Subscription.CancelAtPeriodEnd,
                    parts.Subscription.CurrentPeriodEnd,
                    ownedProjects,
                    shared.Count),
                ServerJson.Options),
        };
}
