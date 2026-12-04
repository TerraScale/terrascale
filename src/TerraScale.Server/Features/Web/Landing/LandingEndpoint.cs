using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Landing;

public sealed class LandingEndpoint(ServerConfig config, RequestAuth auth) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/");
        AllowAnonymous();
        Tags("Web");
        Produces(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        var isSignedIn = session switch
        {
            AuthenticatedUser => true,
            UnauthorizedCaller => false,
        };
        var body = LandingTemplate.Render(config.Region, config.Node, isSignedIn);
        return WebHtml.HtmlResult(WebHtml.RenderPage("TerraScale — Hybrid Document & SQL Platform", body, "landing-page"));
    }
}
