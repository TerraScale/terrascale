using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthAuthorizeEndpoint(RequestAuth auth, AuthStore authStore, OAuthConsentTokens consentTokens) : EndpointWithoutRequest<IResult>
{
    private const int MaxParameterLength = 512;

    private readonly record struct AuthorizeRequestInvalid(string Code, string Message);

    private readonly union AuthorizeParametersOutcome(OAuthConsentRequestParameters, AuthorizeRequestInvalid);

    public override void Configure()
    {
        Get("/oauth/authorize");
        AllowAnonymous();
        Tags("OAuth");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status302Found);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        if (AuthHttp.QueryValue(HttpContext, "client_id") is not { Length: <= MaxParameterLength } clientId)
        {
            return Invalid("invalid_request", "client_id is required.");
        }

        var lookup = await authStore.GetOAuthClientByClientIdAsync(clientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client => await ValidateAndRouteAsync(client.Info, cancellationToken),
            OAuthClientNotFound => Invalid("invalid_client", "Unknown client_id."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ValidateAndRouteAsync(OAuthClientInfo client, CancellationToken cancellationToken)
    {
        var parameters = ReadParameters(client);
        return parameters switch
        {
            OAuthConsentRequestParameters valid => await RouteAsync(valid, cancellationToken),
            AuthorizeRequestInvalid invalid => Invalid(invalid.Code, invalid.Message),
        };
    }

    private async ValueTask<IResult> RouteAsync(OAuthConsentRequestParameters parameters, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user when RequestAuth.ExtractToken(HttpContext) is { } sessionToken =>
                Results.Redirect($"/oauth/consent?request={Uri.EscapeDataString(consentTokens.Issue(parameters, user.UserId, sessionToken))}"),
            AuthenticatedUser => RedirectToLogin(),
            AuthenticatedApiKey => RedirectToLogin(),
            UnauthorizedCaller => RedirectToLogin(),
        };
    }

    private IResult RedirectToLogin()
    {
        var authorizeUrl = $"{HttpContext.Request.Path}{HttpContext.Request.QueryString}";
        return Results.Redirect($"/login?next={Uri.EscapeDataString(authorizeUrl)}");
    }

    private AuthorizeParametersOutcome ReadParameters(OAuthClientInfo client)
    {
        if (AuthHttp.QueryValue(HttpContext, "redirect_uri") is not { Length: <= 2048 } redirectUri)
        {
            return new AuthorizeRequestInvalid("invalid_request", "redirect_uri is required.");
        }
        if (!client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal))
        {
            return new AuthorizeRequestInvalid("invalid_request", "redirect_uri is not registered for this client.");
        }
        if (AuthHttp.QueryValue(HttpContext, "response_type") is not "code")
        {
            return new AuthorizeRequestInvalid("unsupported_response_type", "response_type must be 'code'.");
        }
        if (AuthHttp.QueryValue(HttpContext, "code_challenge") is not { } codeChallenge || !CryptoService.IsValidS256Challenge(codeChallenge))
        {
            return new AuthorizeRequestInvalid("invalid_request", "code_challenge must be a 43 character base64url S256 challenge.");
        }
        if (AuthHttp.QueryValue(HttpContext, "code_challenge_method") is not AuthStore.PkceMethod)
        {
            return new AuthorizeRequestInvalid("invalid_request", "code_challenge_method must be 'S256'.");
        }

        var query = HttpContext.Request.Query;
        if (query["scope"].Count > 1 || query["state"].Count > 1 || query["nonce"].Count > 1)
        {
            return new AuthorizeRequestInvalid("invalid_request", "scope, state and nonce may each appear only once.");
        }

        var allowed = OAuthScopes.Parse(client.Scopes);
        var requested = AuthHttp.QueryValue(HttpContext, "scope") is { } scope ? OAuthScopes.Parse(scope) : allowed;
        if (requested.Length == 0 || !OAuthScopes.AreSupported(requested) || !OAuthScopes.IsSubset(requested, allowed))
        {
            return new AuthorizeRequestInvalid("invalid_scope", "Requested scope is not allowed for this client.");
        }

        var state = AuthHttp.QueryValue(HttpContext, "state");
        var nonce = AuthHttp.QueryValue(HttpContext, "nonce");
        if (state is { Length: > MaxParameterLength } || nonce is { Length: > MaxParameterLength })
        {
            return new AuthorizeRequestInvalid("invalid_request", "state and nonce must be at most 512 characters.");
        }

        return new OAuthConsentRequestParameters(
            client.ClientId,
            redirectUri,
            OAuthScopes.Join(requested),
            state,
            nonce,
            codeChallenge,
            AuthStore.PkceMethod);
    }

    private static IResult Invalid(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, code, message);
}
