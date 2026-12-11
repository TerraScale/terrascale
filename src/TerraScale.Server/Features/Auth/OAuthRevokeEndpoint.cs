using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthRevokeEndpoint(AuthStore authStore, OidcKeyService keys) : Endpoint<OAuthRevokeRequest, IResult>
{
    private const string AccessTokenHint = "access_token";
    private const string RefreshTokenHint = "refresh_token";

    public override void Configure()
    {
        Post("/oauth/revoke");
        AllowAnonymous();
        Tags("OAuth");
        Summary("Revoke OAuth token");
        Description("RFC 7009 token revocation for OAuth clients; authenticate the client with client_id and client_secret.");
        Accepts<OAuthRevokeRequest>("application/x-www-form-urlencoded", "application/json");
        Produces<OAuthRevokeResponse>(StatusCodes.Status200OK);
        Produces<OAuthErrorResponse>(StatusCodes.Status400BadRequest);
        Produces<OAuthErrorResponse>(StatusCodes.Status401Unauthorized);
    }

    protected override async ValueTask<Bound<OAuthRevokeRequest>> BindAsync(CancellationToken cancellationToken)
    {
        if (!HttpContext.Request.HasFormContentType)
        {
            return await base.BindAsync(cancellationToken);
        }

        var read = await OAuthClientAuth.ReadFormAsync(HttpContext, cancellationToken);
        return read switch
        {
            OAuthForm form => new OAuthRevokeRequest(
                OAuthClientAuth.FormValue(form.Values, "token"),
                OAuthClientAuth.FormValue(form.Values, "token_type_hint"),
                OAuthClientAuth.FormValue(form.Values, "client_id"),
                OAuthClientAuth.FormValue(form.Values, "client_secret")),
            Validation invalid => invalid,
        };
    }

    public override async ValueTask<IResult> HandleAsync(OAuthRevokeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (request.Token is not { Length: > 0 } token)
        {
            return AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", "token is required.");
        }
        if (request.TokenTypeHint is { } hint && hint is not (AccessTokenHint or RefreshTokenHint))
        {
            return AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "unsupported_token_type", "token_type_hint must be 'access_token' or 'refresh_token'.");
        }

        var authenticated = await OAuthClientAuth.AuthenticateAsync(HttpContext, authStore, request.ClientId, request.ClientSecret, cancellationToken);
        return authenticated switch
        {
            OAuthClientAuthenticated client => await RevokeAsync(client.Client, token, cancellationToken),
            OAuthClientRejected rejected => OAuthClientAuth.InvalidClient(HttpContext, rejected.UsedBasic),
            OAuthClientCredentialsConflict conflict => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_request", conflict.Reason),
            SystemStorageError s => AuthHttp.OAuthError(StatusCodes.Status500InternalServerError, "server_error", s.Message),
        };
    }

    private async ValueTask<IResult> RevokeAsync(OAuthClientInfo client, string token, CancellationToken cancellationToken)
    {
        if (token.StartsWith("ts_rt_", StringComparison.Ordinal))
        {
            var revoked = await authStore.RevokeRefreshTokenAsync(token, client.ClientId, cancellationToken);
            return revoked switch
            {
                RefreshTokenRevoked => Results.Json(new OAuthRevokeResponse(true), ServerJson.Options),
                SystemStorageError s => AuthHttp.OAuthError(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", s.Message),
            };
        }

        var validated = await keys.ValidateAccessTokenAsync(token, cancellationToken);
        return validated switch
        {
            ValidatedOidcToken valid when string.Equals(valid.ClientId, client.ClientId, StringComparison.Ordinal)
                && valid.Family is { Length: > 0 } family => await authStore.RevokeFamilyByIdAsync(family, valid.Subject, cancellationToken) switch
                {
                    RefreshTokenRevoked => Results.Json(new OAuthRevokeResponse(true), ServerJson.Options),
                    SystemStorageError s => AuthHttp.OAuthError(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", s.Message),
                },
            ValidatedOidcToken => Results.Json(new OAuthRevokeResponse(true), ServerJson.Options),
            InvalidOidcToken => Results.Json(new OAuthRevokeResponse(true), ServerJson.Options),
            SystemStorageError s => AuthHttp.OAuthError(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", s.Message),
        };
    }
}
