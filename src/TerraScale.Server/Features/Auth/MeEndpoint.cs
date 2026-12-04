using System.Diagnostics;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class MeEndpoint(RequestAuth auth) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/me");
        AuthenticateInHandler();
        Tags("Auth");
        Produces<UserInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => Results.Json(new UserInfo(user.UserId, user.Email, user.Name, DateTimeOffset.MinValue), ServerJsonContext.Default.UserInfo),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
            null => throw new UnreachableException(),
        };
    }
}
