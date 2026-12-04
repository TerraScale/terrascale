using System.Text;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Binding;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthTokenEndpoint(AuthStore authStore, OidcKeyService keys, ServerConfig config) : Endpoint<OAuthTokenRequest, IResult>
{
    private const string AuthorizationCodeGrantType = "authorization_code";
    private const string RefreshTokenGrantType = "refresh_token";
    private const string BasicScheme = "Basic ";

    private readonly record struct ClientCredentials(string ClientId, string? ClientSecret, bool FromBasic);

    public override void Configure()
    {
        Post("/oauth/token");
        AllowAnonymous();
        Tags("OAuth");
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

        var form = await HttpContext.Request.ReadFormAsync(cancellationToken);
        return new OAuthTokenRequest(
            FormValue(form, "grant_type"),
            FormValue(form, "code"),
            FormValue(form, "redirect_uri"),
            FormValue(form, "client_id"),
            FormValue(form, "client_secret"),
            FormValue(form, "code_verifier"),
            FormValue(form, "refresh_token"),
            FormValue(form, "scope"));
    }

    public override async ValueTask<IResult> HandleAsync(OAuthTokenRequest request, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        HttpContext.Response.Headers.Pragma = "no-cache";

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

        var authorization = HttpContext.Request.Headers.Authorization.ToString();
        var usesBasic = authorization.StartsWith(BasicScheme, StringComparison.OrdinalIgnoreCase);
        if (ResolveClientCredentials(request, authorization, usesBasic) is not { } credentials)
        {
            return InvalidClient(usesBasic);
        }

        var lookup = await authStore.GetOAuthClientByClientIdAsync(credentials.ClientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client when IsAuthenticated(client, credentials) =>
                await GrantAsync(grantType, client.Info, request, cancellationToken),
            OAuthClientRecord => InvalidClient(credentials.FromBasic),
            OAuthClientNotFound => InvalidClient(credentials.FromBasic),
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

        var consumed = await authStore.ConsumeAuthCodeAsync(code, client.ClientId, redirectUri, codeVerifier, cancellationToken);
        return consumed switch
        {
            AuthCodeGrant grant => await IssueTokensAsync(client.ClientId, grant.UserId, grant.Scope, grant.Nonce, refreshToken: null, cancellationToken),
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

        var rotated = await authStore.RotateRefreshTokenAsync(refreshToken, client.ClientId, cancellationToken);
        return rotated switch
        {
            RotatedRefreshToken token when !OAuthScopes.Includes(token.Scope, OAuthScopes.OfflineAccess) =>
                AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", "The grant does not include the offline_access scope."),
            RotatedRefreshToken token => await IssueTokensAsync(client.ClientId, token.UserId, token.Scope, nonce: null, token.Token, cancellationToken),
            RefreshTokenInvalid invalid => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", invalid.Reason),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private async ValueTask<IResult> IssueTokensAsync(
        string clientId,
        string userId,
        string scope,
        string? nonce,
        string? refreshToken,
        CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetUserClaimsAsync(userId, cancellationToken);
        return lookup switch
        {
            OidcUserClaims user when refreshToken is { } rotated => TokenResult(user, clientId, scope, nonce, rotated),
            OidcUserClaims user when OAuthScopes.Includes(scope, OAuthScopes.OfflineAccess) =>
                await IssueWithNewRefreshTokenAsync(user, clientId, scope, nonce, cancellationToken),
            OidcUserClaims user => TokenResult(user, clientId, scope, nonce, refreshToken: null),
            UserNotFound => AuthHttp.OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", "The user for this grant no longer exists."),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private async ValueTask<IResult> IssueWithNewRefreshTokenAsync(
        OidcUserClaims user,
        string clientId,
        string scope,
        string? nonce,
        CancellationToken cancellationToken)
    {
        var issued = await authStore.IssueRefreshTokenAsync(clientId, user.User.Id, scope, cancellationToken);
        return issued switch
        {
            IssuedRefreshToken token => TokenResult(user, clientId, scope, nonce, token.Token),
            SystemStorageError s => ServerError(s.Message),
        };
    }

    private IResult TokenResult(OidcUserClaims user, string clientId, string scope, string? nonce, string? refreshToken)
    {
        var accessToken = keys.CreateAccessToken(user, clientId, scope);
        var idToken = OAuthScopes.Includes(scope, OAuthScopes.OpenId) ? keys.CreateIdToken(user, clientId, scope, nonce) : null;
        var response = new OAuthTokenResponse(
            accessToken,
            "Bearer",
            (long)config.Oidc.AccessTokenLifetime.TotalSeconds,
            refreshToken,
            idToken,
            scope);
        return Results.Json(response, ServerJson.Options);
    }

    private bool IsAuthenticated(OAuthClientRecord client, ClientCredentials credentials) =>
        client.Info.IsPublic
        || (credentials.ClientSecret is { Length: > 0 } secret && authStore.VerifyClientSecret(client, secret));

    private IResult InvalidClient(bool usedBasic)
    {
        if (usedBasic)
        {
            HttpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"terrascale\"";
        }

        return AuthHttp.OAuthError(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.");
    }

    private static IResult ServerError(string message) =>
        AuthHttp.OAuthError(StatusCodes.Status500InternalServerError, "server_error", message);

    private static ClientCredentials? ResolveClientCredentials(OAuthTokenRequest request, string authorization, bool usesBasic)
    {
        if (!usesBasic)
        {
            return request.ClientId is { Length: > 0 } clientId
                ? new ClientCredentials(clientId, request.ClientSecret, FromBasic: false)
                : null;
        }

        return ParseBasic(authorization) is { } basic
            && (request.ClientId is null || string.Equals(request.ClientId, basic.ClientId, StringComparison.Ordinal))
            ? basic
            : null;
    }

    private static ClientCredentials? ParseBasic(string authorization)
    {
        var encoded = authorization[BasicScheme.Length..].Trim();
        var buffer = new byte[encoded.Length];
        if (!Convert.TryFromBase64String(encoded, buffer, out var written))
        {
            return null;
        }

        var decoded = Encoding.UTF8.GetString(buffer, 0, written);
        var separator = decoded.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0
            || FormUnescape(decoded[..separator]) is not { Length: > 0 } clientId
            || FormUnescape(decoded[(separator + 1)..]) is not { } clientSecret)
        {
            return null;
        }

        return new ClientCredentials(clientId, clientSecret, FromBasic: true);
    }

    private static string? FormUnescape(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '%')
            {
                continue;
            }
            if (i + 2 >= value.Length || !char.IsAsciiHexDigit(value[i + 1]) || !char.IsAsciiHexDigit(value[i + 2]))
            {
                return null;
            }
        }

        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static string? FormValue(IFormCollection form, string key) =>
        form.TryGetValue(key, out var values) && values.Count == 1 && values[0] is { Length: > 0 } value ? value : null;
}
