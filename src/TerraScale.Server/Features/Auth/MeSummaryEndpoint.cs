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
        var user = await authStore.GetUserByIdAsync(caller.UserId, cancellationToken);
        return user switch
        {
            UserInfo info => await LoadMfaAsync(info, cancellationToken),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> LoadMfaAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var enabled = await mfaStore.IsEnabledAsync(user.Id, cancellationToken);
        return enabled switch
        {
            bool mfaEnabled => await LoadProvidersAsync(user, mfaEnabled, cancellationToken),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> LoadProvidersAsync(UserInfo user, bool mfaEnabled, CancellationToken cancellationToken)
    {
        var identities = await authStore.ListSocialIdentitiesAsync(user.Id, cancellationToken);
        return identities switch
        {
            IReadOnlyList<SocialIdentityInfo> items => await LoadSubscriptionAsync(
                user,
                mfaEnabled,
                [.. items.Select(static item => item.Provider)],
                cancellationToken),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> LoadSubscriptionAsync(
        UserInfo user,
        bool mfaEnabled,
        IReadOnlyList<string> providers,
        CancellationToken cancellationToken)
    {
        var subscription = await billingStore.GetSubscriptionAsync(user.Id, cancellationToken);
        return subscription switch
        {
            SubscriptionInfo info => await LoadProjectsAsync(
                new SummaryParts(user, mfaEnabled, providers, new SummarySubscription(info.PlanSlug, info.PlanName, info.Status, info.CancelAtPeriodEnd, info.CurrentPeriodEnd)),
                cancellationToken),
            BillingNotFound => await LoadProjectsAsync(
                new SummaryParts(user, mfaEnabled, providers, new SummarySubscription("free", "Free", "active", false, null)),
                cancellationToken),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> LoadProjectsAsync(SummaryParts parts, CancellationToken cancellationToken)
    {
        var owned = await systemStore.ListProjectsAsync(parts.User.Id, cancellationToken);
        return owned switch
        {
            IReadOnlyList<ProjectInfo> projects => await LoadSharedAsync(parts, projects.Count, cancellationToken),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> LoadSharedAsync(SummaryParts parts, int ownedProjects, CancellationToken cancellationToken)
    {
        var memberships = await team.ListMembershipsForUserAsync(parts.User.Id, cancellationToken);
        return memberships switch
        {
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
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
