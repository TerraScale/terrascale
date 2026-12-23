using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed record FindAccountsRequest(IReadOnlyList<string>? Accounts);

public sealed record AccountListResponse(IReadOnlyList<UserInfo> Items);

public sealed class FindAccountsEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<FindAccountsRequest, IResult>
{
    private const int MaxAccounts = 500;
    private const int MaxAccountLength = 320;

    public override void Configure()
    {
        Post("/auth/accounts/find");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Find console accounts");
        Description("Finds console accounts by email address or user ID, up to 500 at a time. Accounts that do not exist are left out of the answer. Requires the platform owner's user session.");
        Produces<AccountListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(FindAccountsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AuthHttp.NoStore(HttpContext);
        return await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, PlatformIdentity.ProjectId, cancellationToken) switch
        {
            OwnerSessionGranted => await FindAsync(request.Accounts, cancellationToken),
            AccessDenied { StatusCode: StatusCodes.Status401Unauthorized or StatusCodes.Status500InternalServerError } denied => OwnerSessionAccess.Denied(denied),
            AccessDenied => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "platform_owner_only", "Only the verified platform owner can find accounts."),
        };
    }

    private async ValueTask<IResult> FindAsync(IReadOnlyList<string>? accounts, CancellationToken cancellationToken)
    {
        if (accounts is not { Count: > 0 and <= MaxAccounts } || accounts.Any(static item => string.IsNullOrWhiteSpace(item) || item.Length > MaxAccountLength))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"Send 1 to {MaxAccounts} email addresses or user IDs.");
        }

        return await systemStore.FindAccountsAsync([.. accounts.Select(static item => item.Trim())], cancellationToken) switch
        {
            List<UserInfo> items => Results.Json(new AccountListResponse(items), ServerJson.Options),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
    }
}
