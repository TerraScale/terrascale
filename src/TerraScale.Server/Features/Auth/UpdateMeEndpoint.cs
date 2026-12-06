using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class UpdateMeEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<UpdateProfileRequest, IResult>
{
    public override void Configure()
    {
        Patch("/auth/me");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Update current user");
        Description("Updates the signed-in user's profile. Requires a user session.");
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
            UserInfo info => Results.Json(info, ServerJson.Options),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
