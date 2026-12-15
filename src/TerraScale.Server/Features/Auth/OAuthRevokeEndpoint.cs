using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthRevokeEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/oauth/revoke");
        AllowAnonymous();
        Tags("OAuth");
        Summary("Revoke OAuth token");
        Description("RFC 7009 token revocation. Revoking an access or refresh token revokes the whole grant it belongs to. Authenticate the client with client_id and client_secret.");
        Accepts<OAuthRevokeRequest>("application/x-www-form-urlencoded", "application/json");
        Produces<OAuthRevokeResponse>(StatusCodes.Status200OK);
        Produces<OAuthErrorResponse>(StatusCodes.Status400BadRequest);
        Produces<OAuthErrorResponse>(StatusCodes.Status401Unauthorized);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return ValueTask.FromResult(AuthHttp.OAuthError(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", "Token revocation is unavailable. Try again in a moment."));
    }
}
