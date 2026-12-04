using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthAuthorizeEndpoint(RequestAuth auth, AuthStore authStore) : EndpointWithoutRequest<IResult>
{
    private const int MaxParameterLength = 512;

    public override void Configure()
    {
        Get("/oauth/authorize");
        AuthenticateInHandler();
        Tags("OAuth");
        Produces(StatusCodes.Status302Found);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await AuthorizeAsync(user, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "forbidden",
                "A signed-in user session is required to authorize an OAuth client."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> AuthorizeAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        if (AuthHttp.QueryValue(HttpContext, "client_id") is not { } clientId)
        {
            return Invalid("invalid_request", "client_id is required.");
        }
        if (AuthHttp.QueryValue(HttpContext, "redirect_uri") is not { } redirectUri)
        {
            return Invalid("invalid_request", "redirect_uri is required.");
        }
        if (AuthHttp.QueryValue(HttpContext, "response_type") is not "code")
        {
            return Invalid("unsupported_response_type", "response_type must be 'code'.");
        }
        if (AuthHttp.QueryValue(HttpContext, "code_challenge") is not { Length: >= 43 and <= 128 } codeChallenge)
        {
            return Invalid("invalid_request", "code_challenge must be a 43 to 128 character S256 challenge.");
        }
        if (AuthHttp.QueryValue(HttpContext, "code_challenge_method") is not AuthStore.PkceMethod)
        {
            return Invalid("invalid_request", "code_challenge_method must be 'S256'.");
        }

        var lookup = await authStore.GetOAuthClientByClientIdAsync(clientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client => await IssueCodeAsync(user, client.Info, redirectUri, codeChallenge, cancellationToken),
            OAuthClientNotFound => Invalid("invalid_client", "Unknown client_id."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> IssueCodeAsync(
        AuthenticatedUser user,
        OAuthClientInfo client,
        string redirectUri,
        string codeChallenge,
        CancellationToken cancellationToken)
    {
        if (!client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal))
        {
            return Invalid("invalid_request", "redirect_uri is not registered for this client.");
        }

        var allowed = OAuthScopes.Parse(client.Scopes);
        var requested = AuthHttp.QueryValue(HttpContext, "scope") is { } scope ? OAuthScopes.Parse(scope) : allowed;
        if (requested.Length == 0 || !OAuthScopes.IsSubset(requested, allowed))
        {
            return Invalid("invalid_scope", "Requested scope is not allowed for this client.");
        }

        var state = AuthHttp.QueryValue(HttpContext, "state");
        var nonce = AuthHttp.QueryValue(HttpContext, "nonce");
        if (state is { Length: > MaxParameterLength } || nonce is { Length: > MaxParameterLength })
        {
            return Invalid("invalid_request", "state and nonce must be at most 512 characters.");
        }

        var issued = await authStore.CreateAuthCodeAsync(
            new PendingAuthCode(client.ClientId, user.UserId, redirectUri, OAuthScopes.Join(requested), codeChallenge, AuthStore.PkceMethod, nonce),
            cancellationToken);
        return issued switch
        {
            IssuedAuthCode code => Results.Redirect(RedirectLocation(redirectUri, code.Code, state)),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static string RedirectLocation(string redirectUri, string code, string? state)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { ["code"] = code };
        if (state is not null)
        {
            parameters["state"] = state;
        }

        return QueryHelpers.AddQueryString(redirectUri, parameters);
    }

    private static IResult Invalid(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, code, message);
}
