using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ChangePasswordEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<ChangePasswordRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/password");
        AuthenticateInHandler();
        Tags("Auth");
        Produces<PasswordChangedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(ChangePasswordRequest request, CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ChangeAsync(user, request, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ChangeAsync(AuthenticatedUser user, ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var changed = await systemStore.ChangePasswordAsync(user.UserId, RequestAuth.ExtractToken(HttpContext), request, cancellationToken);
        return changed switch
        {
            PasswordChangedResponse response => Results.Json(response, ServerJson.Options),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            WrongPassword wrong => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_credentials", wrong.Message),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
