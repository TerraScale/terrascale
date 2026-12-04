using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Auth;

public sealed class OAuthConsentPageEndpoint(RequestAuth auth, AuthStore authStore, OAuthConsentTokens consentTokens) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/oauth/consent");
        AllowAnonymous();
        Tags("Web");
        Produces(StatusCodes.Status200OK);
        Produces(StatusCodes.Status302Found);
        Produces(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        ApplyFrameProtection(HttpContext);
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user when RequestAuth.ExtractToken(HttpContext) is { } sessionToken =>
                await RenderAsync(user, sessionToken, cancellationToken),
            AuthenticatedUser => RedirectToLogin(),
            UnauthorizedCaller => RedirectToLogin(),
        };
    }

    public static void ApplyFrameProtection(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    }

    private IResult RedirectToLogin()
    {
        var currentPath = HttpContext.Request.Path + HttpContext.Request.QueryString;
        return Results.Redirect($"/login?next={WebHtml.Url(currentPath)}");
    }

    private async ValueTask<IResult> RenderAsync(AuthenticatedUser user, string sessionToken, CancellationToken cancellationToken)
    {
        var requestToken = WebSession.QueryValue(HttpContext, "request");
        if (requestToken.Length == 0)
        {
            return Error("The authorization request is missing. Return to the application and start sign-in again.");
        }

        var verified = consentTokens.Verify(requestToken, user.UserId, sessionToken);
        return verified switch
        {
            OAuthConsentPayload payload => await RenderForClientAsync(user, payload, requestToken, sessionToken, cancellationToken),
            OAuthConsentInvalid invalid => Error(invalid.Reason),
        };
    }

    private async ValueTask<IResult> RenderForClientAsync(
        AuthenticatedUser user,
        OAuthConsentPayload payload,
        string requestToken,
        string sessionToken,
        CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetOAuthClientByClientIdAsync(payload.ClientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client => WebHtml.HtmlResult(AuthTemplates.ConsentPage(
                user,
                new OAuthConsentView(
                    client.Info.Name,
                    client.Info.ClientId,
                    payload.RedirectUri,
                    OAuthScopes.Parse(payload.Scope),
                    requestToken,
                    consentTokens.CsrfToken(requestToken, sessionToken)))),
            OAuthClientNotFound => Error("The application requesting access no longer exists."),
            SystemStorageError => Error("The authorization request could not be loaded. Try again in a moment."),
        };
    }

    private static IResult Error(string message) =>
        WebHtml.HtmlResult(AuthTemplates.ConsentErrorPage(message), StatusCodes.Status400BadRequest);
}
