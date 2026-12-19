namespace TerraScale.Sdk;

public sealed record AccountSummary(
    UserInfo User,
    bool MfaEnabled,
    IReadOnlyList<string> LinkedProviders,
    string PlanSlug,
    string PlanName,
    string SubscriptionStatus,
    bool CancelAtPeriodEnd,
    DateTimeOffset? CurrentPeriodEnd,
    int OwnedProjects,
    int SharedProjects)
{
    public bool IsPastDue => SubscriptionStatus is "past_due" or "unpaid";

    public bool IsPaymentIncomplete => SubscriptionStatus == "incomplete";
}

public sealed record SocialIdentity(string Provider, string Email, DateTimeOffset CreatedAt);

public sealed record SocialIdentityList(IReadOnlyList<SocialIdentity> Items, IReadOnlyList<string> AvailableProviders);

public sealed record SocialIdentityUnlinked(string Provider, bool Unlinked);

public readonly union GetAccountSummaryOutcome(AccountSummary, ApiFailure) : ISdkOutcome<GetAccountSummaryOutcome>
{
    static GetAccountSummaryOutcome ISdkOutcome<GetAccountSummaryOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListSocialIdentitiesOutcome(SocialIdentityList, ApiFailure) : ISdkOutcome<ListSocialIdentitiesOutcome>
{
    static ListSocialIdentitiesOutcome ISdkOutcome<ListSocialIdentitiesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UnlinkSocialIdentityOutcome(SocialIdentityUnlinked, ApiFailure) : ISdkOutcome<UnlinkSocialIdentityOutcome>
{
    static UnlinkSocialIdentityOutcome ISdkOutcome<UnlinkSocialIdentityOutcome>.FromFailure(ApiFailure failure) => failure;
}
