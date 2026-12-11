using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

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
        ValueTask.FromResult(AuthRenderer.VerifyEmail(new VerifyEmailPageModel(DashboardUrls.Query(HttpContext, "token"))));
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
        var outcome = await AuthViewModel.VerifyEmailAsync(sdk.ForSession(HttpContext), token, cancellationToken);
        return outcome switch
        {
            EmailVerifiedDone => AuthRenderer.VerifyEmail(new VerifyEmailPageModel(Token: null, Done: true)),
            EmailVerifyMissingToken => AuthRenderer.VerifyEmail(new VerifyEmailPageModel(token)),
            AuthFailed failed => AuthRenderer.VerifyEmail(new VerifyEmailPageModel(Token: null, Error: failed.Error)),
        };
    }
}
