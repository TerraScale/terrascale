using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OAuthConsentDecisionEndpoint(
    RequestAuth auth,
    AuthStore authStore,
    OAuthConsentTokens consentTokens,
    AuthLedger ledger,
    CryptoService crypto) : EndpointWithoutRequest<IResult>
{
    private const string ApproveDecision = "approve";
    private const string DenyDecision = "deny";

    private readonly record struct ConsentForm(string RequestToken, string CsrfToken, string Decision);

    public override void Configure()
    {
        Post("/oauth/consent");
        AllowAnonymous();
        Tags("OAuth");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status302Found);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        OAuthFrameProtection.Apply(HttpContext);
        if (!HttpContext.Request.HasFormContentType)
        {
            return Invalid("invalid_request", "The consent decision must be submitted as a form.");
        }

        IFormCollection form;
        try
        {
            form = await HttpContext.Request.ReadFormAsync(cancellationToken);
        }
        catch (InvalidDataException)
        {
            return Invalid("invalid_request", "The consent form body is malformed or too large.");
        }

        var submitted = new ConsentForm(FormValue(form, "request"), FormValue(form, "csrf_token"), FormValue(form, "decision"));
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user when RequestAuth.ExtractToken(HttpContext) is { } sessionToken =>
                await DecideAsync(user, sessionToken, submitted, cancellationToken),
            AuthenticatedUser => Unauthorized("A signed-in user session is required."),
            AuthenticatedApiKey => Unauthorized("A signed-in user session is required; API keys cannot grant consent."),
            UnauthorizedCaller u => Unauthorized(u.Reason),
        };
    }

    private async ValueTask<IResult> DecideAsync(
        AuthenticatedUser user,
        string sessionToken,
        ConsentForm submitted,
        CancellationToken cancellationToken)
    {
        var verified = await consentTokens.VerifyAsync(submitted.RequestToken, user.UserId, sessionToken, cancellationToken);
        return verified switch
        {
            OAuthConsentPayload when !consentTokens.VerifyCsrf(submitted.RequestToken, sessionToken, submitted.CsrfToken) =>
                RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "csrf_invalid", "The consent form CSRF token is missing or invalid."),
            OAuthConsentPayload when submitted.Decision is not (ApproveDecision or DenyDecision) =>
                Invalid("invalid_request", "decision must be 'approve' or 'deny'."),
            OAuthConsentPayload payload => await ConsumeAndApplyAsync(payload, submitted.Decision, cancellationToken),
            OAuthConsentInvalid invalid => Invalid("invalid_request", invalid.Reason),
        };
    }

    private async ValueTask<IResult> ConsumeAndApplyAsync(OAuthConsentPayload payload, string decision, CancellationToken cancellationToken)
    {
        var consumed = await consentTokens.TryConsumeAsync(payload, cancellationToken);
        return consumed switch
        {
            bool fresh when fresh => await RecordAsync(payload, decision, cancellationToken),
            bool => Invalid("invalid_request", "The consent request was already used. Start the sign-in again from the application."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> RecordAsync(OAuthConsentPayload payload, string decision, CancellationToken cancellationToken)
    {
        var familyId = decision == ApproveDecision ? crypto.GenerateUrlSafeToken(16) : string.Empty;
        var redemption = new Redemption(
            RedemptionKind.Consent,
            ledger.TokenKey("consent", payload.Jti),
            payload.UserId,
            familyId,
            null,
            DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt));
        var reuse = await ledger.RecordAndCheckAsync([redemption], cancellationToken);
        return reuse switch
        {
            SingleRedemption => await ApplyDecisionAsync(payload, decision, familyId, cancellationToken),
            ReuseDetected => Invalid("invalid_request", "The consent request was already used on another server; every grant made with it was revoked. Start the sign-in again from the application."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ApplyDecisionAsync(OAuthConsentPayload payload, string decision, string familyId, CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetOAuthClientByClientIdAsync(payload.ClientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client when !client.Info.RedirectUris.Contains(payload.RedirectUri, StringComparer.Ordinal) =>
                Invalid("invalid_request", "redirect_uri is no longer registered for this client."),
            OAuthClientRecord when decision == DenyDecision =>
                Results.Redirect(RedirectLocation(payload.RedirectUri, "error", "access_denied", payload.State)),
            OAuthClientRecord => await IssueCodeAsync(payload, familyId, cancellationToken),
            OAuthClientNotFound => Invalid("invalid_client", "Unknown client_id."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> IssueCodeAsync(OAuthConsentPayload payload, string familyId, CancellationToken cancellationToken)
    {
        var issued = await authStore.CreateAuthCodeAsync(
            new PendingAuthCode(
                payload.ClientId,
                payload.UserId,
                payload.RedirectUri,
                payload.Scope,
                payload.CodeChallenge,
                payload.CodeChallengeMethod,
                payload.Nonce,
                familyId),
            cancellationToken);
        return issued switch
        {
            IssuedAuthCode code => Results.Redirect(RedirectLocation(payload.RedirectUri, "code", code.Code, payload.State)),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static string RedirectLocation(string redirectUri, string key, string value, string? state)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value };
        if (state is not null)
        {
            parameters["state"] = state;
        }

        return QueryHelpers.AddQueryString(redirectUri, parameters);
    }

    private static string FormValue(IFormCollection form, string key) =>
        form.TryGetValue(key, out var values) && values.Count == 1 && values[0] is { } value ? value : string.Empty;

    private static IResult Unauthorized(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", message);

    private static IResult Invalid(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, code, message);
}
