namespace TerraScale;

internal sealed record FindAccountsRequest(IReadOnlyList<string> Accounts);

public readonly union FindAccountsOutcome(IReadOnlyList<UserInfo>, ApiFailure) : ISdkOutcome<FindAccountsOutcome>
{
    static FindAccountsOutcome ISdkOutcome<FindAccountsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed partial class AuthClient
{
    public Task<FindAccountsOutcome> FindAccountsAsync(IReadOnlyList<string> accounts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        return _transport.SendBodyAsync<FindAccountsRequest, ItemsResponse<UserInfo>, FindAccountsOutcome>(
            HttpMethod.Post,
            "auth/accounts/find",
            new FindAccountsRequest(accounts),
            SdkWireJsonContext.Default.FindAccountsRequest,
            SdkWireJsonContext.Default.ItemsResponseUserInfo,
            static body => new FindAccountsOutcome(body.Items),
            cancellationToken);
    }
}
