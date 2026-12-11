using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthTokenEndpoint(AuthStore authStore, OidcKeyService keys, ServerConfig config) : Endpoint<OAuthTokenRequest, IResult>
{
    private const string AuthorizationCodeGrantType = "authorization_code";
    private const string RefreshTokenGrantType = "refresh_token";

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

    protected override async ValueTask<Bound<OAuthTokenRequest>> BindAsync(CancellationToken cancellationToken)
    {
        if (!HttpContext.Request.HasFormContentType)
        {
            return await base.BindAsync(cancellationToken);
        }

        var read = await OAuthClientAuth.ReadFormAsync(HttpContext, cancellationToken);
        return read switch
        {
            OAuthForm form => new OAuthTokenRequest(
                OAuthClientAuth.FormValue(form.Values, "grant_type"),
                OAuthClientAuth.FormValue(form.Values, "code"),
                OAuthClientAuth.FormValue(form.Values, "redirect_uri"),
                OAuthClientAuth.FormValue(form.Values, "client_id"),
                OAuthClientAuth.FormValue(form.Values, "client_secret"),
                OAuthClientAuth.FormValue(form.Values, "code_verifier"),
                OAuthClientAuth.FormValue(form.Values, "refresh_token"),
                OAuthClientAuth.FormValue(form.Values, "scope")),
            Validation invalid => invalid,
        };
    }

    public override async ValueTask<IResult> HandleAsync(OAuthTokenRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (HttpContext.Request.HasFormContentType)
        {
            var form = await HttpContext.Request.ReadFormAsync(cancellationToken);
            if (form["scope"] is { Count: > 1 } or [{ Length: > OAuthClientAuth.MaxFormValueLength }])
            {
                return AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", $"scope may appear only once and must be at most {OAuthClientAuth.MaxFormValueLength} characters.");
            }
        }

        if (request.GrantType is not { Length: > 0 } grantType)
        {
            return AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", "grant_type is required.");
        }
        if (grantType is not (AuthorizationCodeGrantType or RefreshTokenGrantType))
        {
            return AuthHttp.OAuthError(
                StatusCodes.Status400BadRequest,
                "unsupported_grant_type",
                "grant_type must be 'authorization_code' or 'refresh_token'.");
        }

        var authenticated = await OAuthClientAuth.AuthenticateAsync(HttpContext, authStore, request.ClientId, request.ClientSecret, cancellationToken);
        return authenticated switch
        {
            OAuthClientAuthenticated client => await GrantAsync(grantType, client.Client, request, cancellationToken),
            OAuthClientRejected rejected => OAuthClientAuth.InvalidClient(HttpContext, rejected.UsedBasic),
            OAuthClientCredentialsConflict conflict => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", conflict.Reason),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private async ValueTask<IResult> GrantAsync(
        string grantType,
        OAuthClientInfo client,
        OAuthTokenRequest request,
        CancellationToken cancellationToken) =>
        grantType == AuthorizationCodeGrantType
            ? await ExchangeCodeAsync(client, request, cancellationToken)
            : await RefreshAsync(client, request, cancellationToken);

    private async ValueTask<IResult> ExchangeCodeAsync(OAuthClientInfo client, OAuthTokenRequest request, CancellationToken cancellationToken)
    {
        if (request.Code is not { Length: > 0 } code
            || request.RedirectUri is not { Length: > 0 } redirectUri
            || request.CodeVerifier is not { Length: > 0 } codeVerifier)
        {
            return AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", "code, redirect_uri and code_verifier are required.");
        }
        if (!CryptoService.IsValidPkceVerifier(codeVerifier))
        {
            return AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", "code_verifier must be 43 to 128 characters of [A-Za-z0-9-._~].");
        }

        var consumed = await authStore.ConsumeAuthCodeAsync(code, client.ClientId, redirectUri, codeVerifier, cancellationToken);
        return consumed switch
        {
            AuthCodeGrant grant => await IssueTokensAsync(
                new TokenGrant(
                    client.ClientId,
                    grant.UserId,
                    grant.Scope,
                    grant.Scope,
                    grant.Nonce,
                    grant,
                    RefreshToken: null,
                    new OAuthGrantOrigin(grant.FamilyId, grant.FamilyHlc, grant.CredentialFingerprint)),
                cancellationToken),
            AuthCodeInvalid invalid => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", invalid.Reason),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private async ValueTask<IResult> RefreshAsync(OAuthClientInfo client, OAuthTokenRequest request, CancellationToken cancellationToken)
    {
        if (request.RefreshToken is not { Length: > 0 } refreshToken)
        {
            return AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", "refresh_token is required.");
        }

        var rotated = await authStore.RotateRefreshTokenAsync(refreshToken, client.ClientId, request.Scope, cancellationToken);
        return rotated switch
        {
            RotatedRefreshToken token when !OAuthScopes.Includes(token.GrantedScope, OAuthScopes.OfflineAccess) =>
                AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", "The grant does not include the offline_access scope."),
            RotatedRefreshToken token => await IssueTokensAsync(
                new TokenGrant(client.ClientId, token.UserId, token.GrantedScope, token.IssuedScope, Nonce: null, Code: null, token.Token, token.Origin),
                cancellationToken),
            RefreshTokenInvalid invalid => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", invalid.Reason),
            RefreshScopeInvalid invalid => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_scope", invalid.Reason),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private sealed record TokenGrant(
        string ClientId,
        string UserId,
        string GrantedScope,
        string IssuedScope,
        string? Nonce,
        AuthCodeGrant? Code,
        string? RefreshToken,
        OAuthGrantOrigin Origin);

    private async ValueTask<IResult> IssueTokensAsync(TokenGrant grant, CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetUserClaimsAsync(grant.UserId, cancellationToken);
        return lookup switch
        {
            OidcUserClaims user when grant.RefreshToken is { } rotated => await TokenResultAsync(user, grant, rotated, cancellationToken),
            OidcUserClaims user when grant.Code is { } code && OAuthScopes.Includes(grant.GrantedScope, OAuthScopes.OfflineAccess) =>
                await IssueWithNewRefreshTokenAsync(user, grant, code, cancellationToken),
            OidcUserClaims user => await TokenResultAsync(user, grant, refreshToken: null, cancellationToken),
            UserNotFound => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", "The user for this grant no longer exists."),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private async ValueTask<IResult> IssueWithNewRefreshTokenAsync(
        OidcUserClaims user,
        TokenGrant grant,
        AuthCodeGrant code,
        CancellationToken cancellationToken)
    {
        var issued = await authStore.IssueRefreshTokenAsync(grant.ClientId, user.User.Id, grant.GrantedScope, code, cancellationToken);
        return issued switch
        {
            IssuedRefreshToken token => await TokenResultAsync(user, grant, token.Token, cancellationToken),
            RefreshTokenInvalid invalid => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", invalid.Reason),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private async ValueTask<IResult> TokenResultAsync(OidcUserClaims user, TokenGrant grant, string? refreshToken, CancellationToken cancellationToken)
    {
        var accessToken = await keys.CreateAccessTokenAsync(user, grant.ClientId, grant.IssuedScope, grant.Origin, cancellationToken);
        var idToken = OAuthScopes.Includes(grant.IssuedScope, OAuthScopes.OpenId)
            ? await keys.CreateIdTokenAsync(user, grant.ClientId, grant.IssuedScope, grant.Nonce, cancellationToken)
            : null;
        var response = new OAuthTokenResponse(
            accessToken,
            "Bearer",
            (long)config.Oidc.AccessTokenLifetime.TotalSeconds,
            refreshToken,
            idToken,
            grant.IssuedScope);
        return Results.Json(response, ServerJson.Options);
    }

    private static IResult ServerError(string message) =>
        AuthHttp.OAuthError(StatusCodes.Status500InternalServerError, "server_error", message);
}
