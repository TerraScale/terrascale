using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Auth;

public sealed class RegisterPageEndpoint(RequestAuth auth) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/register");
        AllowAnonymous();
        Tags("Web");
        Produces(StatusCodes.Status200OK);
        Produces(StatusCodes.Status302Found);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var nextUrl = WebSession.SafeNextUrl(WebSession.QueryValue(HttpContext, "next"));
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser => Results.Redirect(nextUrl),
            UnauthorizedCaller => WebHtml.HtmlResult(AuthTemplates.RegisterPage(nextUrl)),
        };
    }
}
