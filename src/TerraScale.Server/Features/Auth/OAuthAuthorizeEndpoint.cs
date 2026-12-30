using TerraScale.Dashboard.Pages.Auth.Endpoints;
using System.Collections.Immutable;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.OAuth;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthAuthorizeEndpoint(
    RequestAuth auth,
    AuthStore authStore,
    OAuthConsentTokens consentTokens,
    AuthLedger ledger,
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    ServerConfig config) : EndpointWithoutRequest<IResult>
{
    private const int MaxParameterLength = 512;
    private const string ApproveDecision = "approve";
    private const string DenyDecision = "deny";

    private readonly record struct ConsentForm(string RequestToken, string CsrfToken, string Decision);

    public override void Configure()
    {
        Verbs(HttpMethods.Get, HttpMethods.Post);
        Route("/oauth/authorize");
        AllowAnonymous();
        Tags("OAuth");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status302Found);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        OAuthFrameProtection.Apply(HttpContext);
        if (HttpContext.GetOpenIddictServerRequest() is not { } request)
        {
            return Invalid("invalid_request", "The authorization request could not be read.");
        }

        if (request.State is { Length: > MaxParameterLength } || request.Nonce is { Length: > MaxParameterLength })
        {
            return Reject(OpenIddictConstants.Errors.InvalidRequest, "state and nonce must be at most 512 characters.");
        }

        if (request.CodeChallenge is not { } challenge || !CryptoService.IsValidS256Challenge(challenge))
        {
            return Reject(OpenIddictConstants.Errors.InvalidRequest, "A valid S256 code challenge is required.");
        }

        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        var sessionToken = RequestAuth.ExtractToken(HttpContext);
        if (HttpMethods.IsPost(HttpContext.Request.Method))
        {
            return caller switch
            {
                AuthenticatedUser user when sessionToken is not null => await DecideAsync(user, sessionToken, request, cancellationToken),
                AuthenticatedUser => Unauthorized("A signed-in user session is required."),
                AuthenticatedApiKey => Unauthorized("A signed-in user session is required; API keys cannot grant consent."),
                UnauthorizedCaller u => Unauthorized(u.Reason),
            };
        }

        return caller switch
        {
            AuthenticatedUser user when sessionToken is not null => await RouteToConsentAsync(user, sessionToken, request, cancellationToken),
            AuthenticatedUser => RedirectToLogin(request),
            AuthenticatedApiKey => RedirectToLogin(request),
            UnauthorizedCaller => RedirectToLogin(request),
        };
    }

    private async ValueTask<IResult> RouteToConsentAsync(
        AuthenticatedUser user,
        string sessionToken,
        OpenIddictRequest request,
        CancellationToken cancellationToken)
    {
        if (request.HasPromptValue(PromptValues.None))
        {
            return Reject(OpenIddictConstants.Errors.ConsentRequired, "Interactive consent is required.");
        }
        var lookup = await authStore.GetOAuthClientByClientIdAsync(request.ClientId ?? string.Empty, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client => ConsentRedirect(client.Info, user, sessionToken, request),
            OAuthClientNotFound => Invalid("invalid_client", "Unknown client_id."),
            SystemStorageError => StorageError(),
        };
    }

    private IResult ConsentRedirect(OAuthClientInfo client, AuthenticatedUser user, string sessionToken, OpenIddictRequest request)
    {
        var allowed = OAuthScopes.Parse(client.Scopes);
        var requested = request.GetScopes() is { Length: > 0 } scopes ? [.. scopes] : allowed;
        if (requested.Length == 0 || !OAuthScopes.AreSupported(requested) || !OAuthScopes.IsSubset(requested, allowed))
        {
            return Reject(OpenIddictConstants.Errors.InvalidScope, "Requested scope is not allowed for this client.");
        }

        var parameters = new OAuthConsentRequestParameters(
            client.ClientId,
            request.RedirectUri ?? string.Empty,
            OAuthScopes.Join(requested),
            request.State,
            request.Nonce,
            request.CodeChallenge ?? string.Empty,
            request.CodeChallengeMethod ?? AuthStore.PkceMethod);
        return Results.Redirect($"/oauth/consent?request={Uri.EscapeDataString(consentTokens.Issue(parameters, user.UserId, sessionToken))}");
    }

    private IResult RedirectToLogin(OpenIddictRequest request)
    {
        if (request.HasPromptValue(PromptValues.None))
        {
            return Reject(OpenIddictConstants.Errors.LoginRequired, "The user is not signed in.");
        }

        var authorizeUrl = $"{HttpContext.Request.Path}{HttpContext.Request.QueryString}";
        return Results.Redirect($"/login?next={Uri.EscapeDataString(authorizeUrl)}");
    }

    private async ValueTask<IResult> DecideAsync(
        AuthenticatedUser user,
        string sessionToken,
        OpenIddictRequest request,
        CancellationToken cancellationToken)
    {
        var submitted = new ConsentForm(
            (string?)request.GetParameter(OAuthRequestParameters.Consent) ?? string.Empty,
            (string?)request.GetParameter(OAuthRequestParameters.CsrfToken) ?? string.Empty,
            (string?)request.GetParameter(OAuthRequestParameters.Decision) ?? string.Empty);
        var verified = await consentTokens.VerifyAsync(submitted.RequestToken, user.UserId, sessionToken, cancellationToken);
        return verified switch
        {
            OAuthConsentPayload when !consentTokens.VerifyCsrf(submitted.RequestToken, sessionToken, submitted.CsrfToken) =>
                LocalError(StatusCodes.Status403Forbidden, "csrf_invalid", "The consent form CSRF token is missing or invalid."),
            OAuthConsentPayload when submitted.Decision is not (ApproveDecision or DenyDecision) =>
                Invalid("invalid_request", "decision must be 'approve' or 'deny'."),
            OAuthConsentPayload payload => await ConsumeAsync(payload, submitted.Decision, cancellationToken),
            OAuthConsentInvalid invalid => Invalid("invalid_request", invalid.Reason),
        };
    }

    private async ValueTask<IResult> ConsumeAsync(OAuthConsentPayload payload, string decision, CancellationToken cancellationToken)
    {
        var consumed = await consentTokens.TryConsumeAsync(payload, cancellationToken);
        return consumed switch
        {
            bool fresh when fresh && decision == DenyDecision => await DenyAsync(payload, cancellationToken),
            bool fresh when fresh => await ApproveAsync(payload, cancellationToken),
            bool => Invalid("invalid_request", "The consent request was already used. Start the sign-in again from the application."),
            SystemStorageError => StorageError(),
        };
    }

    private async ValueTask<IResult> DenyAsync(OAuthConsentPayload payload, CancellationToken cancellationToken)
    {
        var recorded = await RecordConsentAsync(payload, string.Empty, cancellationToken);
        return recorded switch
        {
            SingleRedemption => Reject(OpenIddictConstants.Errors.AccessDenied, "The user denied the authorization request."),
            ReuseDetected => ReusedConsent(),
            SystemStorageError => StorageError(),
        };
    }

    private async ValueTask<IResult> ApproveAsync(OAuthConsentPayload payload, CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetUserByIdAsync(payload.UserId, cancellationToken);
        return lookup switch
        {
            UserInfo user => await GrantAsync(payload, user, cancellationToken),
            UserNotFound => Unauthorized("The signed-in user no longer exists."),
            SystemStorageError => StorageError(),
        };
    }

    private async ValueTask<IResult> GrantAsync(OAuthConsentPayload payload, UserInfo user, CancellationToken cancellationToken)
    {
        if (await applications.FindByClientIdAsync(payload.ClientId, cancellationToken) is not { } application
            || await applications.GetIdAsync(application, cancellationToken) is not { } applicationId)
        {
            return Invalid("invalid_client", "Unknown client_id.");
        }

        ImmutableArray<string> scopes = [.. OAuthScopes.Parse(payload.Scope)];
        var identity = OAuthPrincipals.Create(user, scopes, config.Oidc.Issuer);
        object authorization;
        try
        {
            authorization = await authorizations.CreateAsync(identity, user.Id, applicationId, AuthorizationTypes.AdHoc, scopes, cancellationToken);
        }
        catch (OpenIddictExceptions.ConcurrencyException)
        {
            return Invalid("invalid_request", "The account or application changed. Start sign-in again.");
        }
        if (await authorizations.GetIdAsync(authorization, cancellationToken) is not { } authorizationId)
        {
            return StorageError();
        }

        identity.SetAuthorizationId(authorizationId);
        var recorded = await RecordConsentAsync(payload, authorizationId, cancellationToken);
        if (recorded is not SingleRedemption)
        {
            await authorizations.TryRevokeAsync(authorization, cancellationToken);
        }

        return recorded switch
        {
            SingleRedemption => Results.SignIn(new System.Security.Claims.ClaimsPrincipal(identity), properties: null, authenticationScheme: OAuthServerSetup.Scheme),
            ReuseDetected => ReusedConsent(),
            SystemStorageError => StorageError(),
        };
    }

    private ValueTask<ReuseCheckOutcome> RecordConsentAsync(OAuthConsentPayload payload, string authorizationId, CancellationToken cancellationToken) =>
        ledger.RecordAndCheckAsync(
            [
                new Redemption(
                    RedemptionKind.Consent,
                    ledger.TokenKey("consent", payload.Jti),
                    payload.UserId,
                    authorizationId,
                    null,
                    DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt)),
            ],
            cancellationToken);

    private IResult ReusedConsent() =>
        Invalid("invalid_request", "The consent request was already used on another server; every grant made with it was revoked. Start the sign-in again from the application.");

    private static IResult Reject(string error, string description) =>
        Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }),
            [OAuthServerSetup.Scheme]);

    private IResult Unauthorized(string message) =>
        LocalError(StatusCodes.Status401Unauthorized, "unauthorized", message);

    private IResult Invalid(string code, string message) =>
        LocalError(StatusCodes.Status400BadRequest, code, message);

    private IResult StorageError() =>
        LocalError(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", "Authorization storage is unavailable.");

    private IResult LocalError(int status, string code, string message) =>
        HttpContext.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
            ? OAuthConsentPageEndpoint.InvalidRequest(message, status)
            : RequestAuth.ErrorResult(status, code, message);
}
