using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class MeEndpoint(RequestAuth auth, AuthStore authStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/me");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Get current user");
        Description("Returns the signed-in user's profile. Requires a user session.");
        Produces<UserInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await LoadUserAsync(user.UserId, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> LoadUserAsync(string userId, CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetUserByIdAsync(userId, cancellationToken);
        return lookup switch
        {
            UserInfo user => Results.Json(user, ServerJson.Options),
            UserNotFound => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Session user no longer exists."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
