namespace TerraScale.Sdk;

public sealed partial class AuthClient
{
    public Task<GetAccountSummaryOutcome> GetSummaryAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AccountSummary, GetAccountSummaryOutcome>(
            "auth/me/summary",
            SdkWireJsonContext.Default.AccountSummary,
            static body => body,
            cancellationToken);

    public Task<ListSocialIdentitiesOutcome> ListSocialIdentitiesAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<SocialIdentityList, ListSocialIdentitiesOutcome>(
            "auth/social",
            SdkWireJsonContext.Default.SocialIdentityList,
            static body => body,
            cancellationToken);

    public Task<UnlinkSocialIdentityOutcome> UnlinkSocialIdentityAsync(string provider, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<SocialIdentityUnlinked, UnlinkSocialIdentityOutcome>(
            $"auth/social/{SdkPath.Segment(provider)}",
            SdkWireJsonContext.Default.SocialIdentityUnlinked,
            static body => body,
            cancellationToken);
}
