using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthUserInfoEndpoint(RequestAuth auth, AuthStore authStore, OidcKeyService keys) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/oauth/userinfo");
        AuthenticateInHandler();
        Tags("OAuth");
        Produces<OidcUserInfoResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (AuthHttp.BearerToken(HttpContext) is { } bearer && IsJwt(bearer))
        {
            var validated = await keys.ValidateAccessTokenAsync(bearer, cancellationToken);
            return validated switch
            {
                ValidatedOidcToken token when OAuthScopes.Includes(token.Scope, OAuthScopes.OpenId) =>
                    await UserInfoAsync(token.Subject, cancellationToken),
                ValidatedOidcToken => BearerError(StatusCodes.Status403Forbidden, "insufficient_scope", "The access token does not include the openid scope."),
                InvalidOidcToken invalid => BearerError(StatusCodes.Status401Unauthorized, "invalid_token", invalid.Reason),
            };
        }

        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await UserInfoAsync(user.UserId, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "A user session or OIDC access token is required."),
            UnauthorizedCaller u => BearerError(StatusCodes.Status401Unauthorized, "invalid_token", u.Reason),
        };
    }

    private async ValueTask<IResult> UserInfoAsync(string userId, CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetUserByIdAsync(userId, cancellationToken);
        return lookup switch
        {
            UserInfo user => Results.Json(
                new OidcUserInfoResponse(user.Id, user.Email, true, user.Name),
                AuthJsonContext.Default.OidcUserInfoResponse),
            UserNotFound => BearerError(StatusCodes.Status401Unauthorized, "invalid_token", "The token subject no longer exists."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult BearerError(int statusCode, string code, string message)
    {
        HttpContext.Response.Headers.WWWAuthenticate = $"Bearer error=\"{code}\"";
        return RequestAuth.ErrorResult(statusCode, code, message);
    }

    private static bool IsJwt(string token) =>
        !token.StartsWith("ts_", StringComparison.Ordinal) && token.Split('.').Length == 3;
}
