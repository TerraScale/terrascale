using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

public sealed class VerifyEmailPageEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.VerifyEmail);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(AuthPages.VerifyEmail(DashboardUrls.Query(HttpContext, "token")));
}

public sealed class VerifyEmailSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.VerifyEmail);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var token = form["token"].Trim();
        if (token.Length == 0)
        {
            return AuthPages.VerifyEmail(token);
        }

        var outcome = await sdk.Anonymous(HttpContext).Auth.VerifyEmailAsync(token, cancellationToken);
        return outcome switch
        {
            EmailVerifiedResponse => AuthPages.VerifyEmail(token: null, done: true),
            ApiFailure failure => AuthPages.VerifyEmail(token: null, error: DashboardErrorMapper.Map(failure)),
        };
    }
}
