using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.OAuth;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthTokenEndpoint(AuthStore authStore, OAuthGrantStore grants, ServerConfig config) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/oauth/token");
        AllowAnonymous();
        Tags("OAuth");
        Summary("Exchange OAuth token");
        Description("OAuth 2.0 token endpoint supporting the authorization_code (with PKCE) and refresh_token grants.");
        Accepts<OAuthTokenRequest>("application/x-www-form-urlencoded", "application/json");
        Produces<OAuthTokenResponse>(StatusCodes.Status200OK);
        Produces<OAuthErrorResponse>(StatusCodes.Status400BadRequest);
        Produces<OAuthErrorResponse>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (HttpContext.GetOpenIddictServerRequest() is not { } request
            || !(request.IsAuthorizationCodeGrantType() || request.IsRefreshTokenGrantType()))
        {
            return Reject(OpenIddictConstants.Errors.UnsupportedGrantType, "grant_type must be 'authorization_code' or 'refresh_token'.");
        }

        var authenticated = await HttpContext.AuthenticateAsync(OAuthServerSetup.Scheme);
        if (authenticated.Principal is not { } principal || principal.GetClaim(Claims.Subject) is not { Length: > 0 } subject)
        {
            return Reject(OpenIddictConstants.Errors.InvalidGrant, "The grant is no longer valid.");
        }

        if (HttpContext.Items[typeof(LegacyGrant)] is LegacyGrant legacy)
        {
            var client = await authStore.GetOAuthClientByClientIdAsync(request.ClientId ?? string.Empty, cancellationToken);
            if (client is SystemStorageError)
            {
                return Reject(OpenIddictConstants.Errors.TemporarilyUnavailable, "Client storage is unavailable.");
            }

            if (client is not OAuthClientRecord current || current.Info.ClientId != legacy.Authorization.ClientId)
            {
                return Reject(OpenIddictConstants.Errors.InvalidGrant, "The client is no longer available.");
            }

            var migrated = await grants.MigrateAsync(legacy, current.Info.Id, cancellationToken);
            if (migrated is SystemStorageError)
            {
                return Reject(OpenIddictConstants.Errors.TemporarilyUnavailable, "Grant storage is unavailable.");
            }

            if (migrated is not OAuthTokenRedeemed redeemed)
            {
                return Reject(OpenIddictConstants.Errors.InvalidGrant, "The grant is no longer valid.");
            }

            principal.SetAuthorizationId(redeemed.Id);
            principal.SetResources(config.Oidc.Issuer);
        }

        var lookup = await authStore.GetUserByIdAsync(subject, cancellationToken);
        return lookup switch
        {
            UserInfo user => Results.SignIn(
                new System.Security.Claims.ClaimsPrincipal(OAuthPrincipals.Refresh(principal, user, request.IsRefreshTokenGrantType() ? request.GetScopes() : [])),
                properties: null,
                authenticationScheme: OAuthServerSetup.Scheme),
            UserNotFound => Reject(OpenIddictConstants.Errors.InvalidGrant, "The user for this grant no longer exists."),
            SystemStorageError => AuthHttp.OAuthError(StatusCodes.Status503ServiceUnavailable, OpenIddictConstants.Errors.TemporarilyUnavailable, "Account storage is unavailable."),
        };
    }

    private static IResult Reject(string error, string description) =>
        Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }),
            [OAuthServerSetup.Scheme]);
}
