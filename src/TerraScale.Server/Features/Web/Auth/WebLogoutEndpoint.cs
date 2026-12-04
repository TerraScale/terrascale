using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Auth;

public sealed class WebLogoutEndpoint(SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/logout");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var token = RequestAuth.ExtractToken(HttpContext);
        if (token is not null)
        {
            await systemStore.RevokeSessionAsync(token, cancellationToken);
        }

        HttpContext.Response.Cookies.Delete(RequestAuth.SessionCookieName, new CookieOptions { Path = "/" });
        return DatastarSse.Stream(async (sse, ct) => await DatastarSse.RedirectAsync(sse, "/login", ct));
    }
}
