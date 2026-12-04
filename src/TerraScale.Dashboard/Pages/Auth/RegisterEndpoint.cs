using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

public sealed class RegisterEndpoint(DashboardSession session, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Register);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var next = AuthPages.NextFrom(HttpContext);
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => Results.Redirect(next),
            DashboardAnonymous => AuthPages.Register(options, next),
            DashboardUnavailable unavailable => AuthPages.Register(options, next, error: DashboardErrorMapper.Map(unavailable.Failure) with { StatusCode = StatusCodes.Status200OK }),
        };
    }
}
