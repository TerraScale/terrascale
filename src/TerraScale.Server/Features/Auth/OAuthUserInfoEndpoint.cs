using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class OAuthUserInfoEndpoint(
    RequestAuth auth,
    AuthStore authStore,
    OidcKeyService keys,
    ILogger<OAuthUserInfoEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    private const string SessionScope = "openid profile email";

    public override void Configure()
    {
        Verbs(HttpMethods.Get, HttpMethods.Post);
        Route("/oauth/userinfo");
        AuthenticateInHandler();
        Tags("OAuth");
        Summary("Get OIDC user info");
        Description("Returns OpenID Connect claims for a bearer access token. GET also accepts a user session.");
        Produces<OidcUserInfoResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (AuthHttp.BearerToken(HttpContext) is { } bearer && IsJwt(bearer))
        {
            var validated = await keys.ValidateAccessTokenAsync(bearer, cancellationToken);
            return validated switch
            {
                ValidatedOidcToken token when OAuthScopes.Includes(token.Scope, OAuthScopes.OpenId) =>
                    await UserInfoAsync(token.Subject, token.Scope, cancellationToken),
                ValidatedOidcToken => BearerError(StatusCodes.Status403Forbidden, "insufficient_scope", "The access token does not include the openid scope."),
                InvalidOidcToken invalid => BearerError(StatusCodes.Status401Unauthorized, "invalid_token", invalid.Reason),
                SystemStorageError s => StorageError(s),
            };
        }

        if (HttpMethods.IsPost(HttpContext.Request.Method))
        {
            return BearerError(StatusCodes.Status401Unauthorized, "invalid_token", "An OIDC bearer access token is required.");
        }

        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await UserInfoAsync(user.UserId, SessionScope, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "A user session or OIDC access token is required."),
            UnauthorizedCaller u => BearerError(StatusCodes.Status401Unauthorized, "invalid_token", u.Reason),
        };
    }

    private async ValueTask<IResult> UserInfoAsync(string userId, string scope, CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetUserClaimsAsync(userId, cancellationToken);
        return lookup switch
        {
            OidcUserClaims user => Results.Json(ToResponse(user, scope), ServerJson.Options),
            UserNotFound => BearerError(StatusCodes.Status401Unauthorized, "invalid_token", "The token subject no longer exists."),
            SystemStorageError s => StorageError(s),
        };
    }

    private static OidcUserInfoResponse ToResponse(OidcUserClaims user, string scope)
    {
        var includeEmail = OAuthScopes.Includes(scope, OAuthScopes.Email);
        return new OidcUserInfoResponse(
            user.User.Id,
            includeEmail ? user.User.Email : null,
            includeEmail ? user.EmailVerified : null,
            OAuthScopes.Includes(scope, OAuthScopes.Profile) ? user.User.Name : null);
    }

    private IResult BearerError(int statusCode, string code, string message)
    {
        HttpContext.Response.Headers.WWWAuthenticate = $"Bearer error=\"{code}\"";
        return RequestAuth.ErrorResult(statusCode, code, message);
    }

    private static bool IsJwt(string token) =>
        !token.StartsWith("ts_", StringComparison.Ordinal) && token.Split('.').Length == 3;

    private IResult StorageError(SystemStorageError failure)
    {
        LogStorageFailure(logger, failure.Message);
        return RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", "User info is temporarily unavailable.");
    }

    [LoggerMessage(EventId = 7314, Level = LogLevel.Error, Message = "OIDC user info failed on auth storage: {Detail}")]
    private static partial void LogStorageFailure(ILogger logger, string detail);
}
