using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public static class AccountAccess
{
    public static async ValueTask<IResult> WithUserAsync(
        RequestAuth auth,
        HttpContext context,
        Func<AuthenticatedUser, ValueTask<IResult>> next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        AuthHttp.NoStore(context);
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await next(user),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    public static IResult UserGone() =>
        RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Session user no longer exists.");

    public static IResult StorageFailure(SystemStorageError failure) =>
        RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message);
}
