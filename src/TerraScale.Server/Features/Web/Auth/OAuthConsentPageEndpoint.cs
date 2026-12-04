using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Auth;

public sealed class OAuthConsentPageEndpoint(RequestAuth auth) : EndpointWithoutRequest<IResult>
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
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => RenderConsent(user),
            UnauthorizedCaller => RedirectToLogin(),
        };
    }

    private IResult RedirectToLogin()
    {
        var currentPath = HttpContext.Request.Path + HttpContext.Request.QueryString;
        return Results.Redirect($"/login?next={WebHtml.Url(currentPath)}");
    }

    private IResult RenderConsent(AuthenticatedUser user)
    {
        var request = new OAuthConsentRequest(
            WebSession.QueryValue(HttpContext, "client_id").Trim(),
            WebSession.QueryValue(HttpContext, "redirect_uri").Trim(),
            WebSession.QueryValue(HttpContext, "scope"),
            WebSession.QueryValue(HttpContext, "state"),
            WebSession.QueryValue(HttpContext, "code_challenge"),
            WebSession.QueryValue(HttpContext, "code_challenge_method"),
            WebSession.QueryValue(HttpContext, "response_type"));
        if (request.ClientId.Length == 0)
        {
            return WebHtml.HtmlResult(
                AuthTemplates.ConsentErrorPage("The authorization request is missing a client_id. Return to the application and start sign-in again."),
                StatusCodes.Status400BadRequest);
        }

        return WebHtml.HtmlResult(AuthTemplates.ConsentPage(user, request));
    }
}
