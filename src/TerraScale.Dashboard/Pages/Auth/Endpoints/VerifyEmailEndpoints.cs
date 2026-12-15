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
        ValueTask.FromResult(AuthRenderer.VerifyEmail(new VerifyEmailPageModel(DashboardUrls.Query(HttpContext, "token").Trim(), Done: AuthPageState.Read(HttpContext, DashboardUrls.VerifyEmail) is not null)));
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
            EmailVerifiedDone => new AuthPageState().Redirect(HttpContext, DashboardUrls.VerifyEmail, DashboardUrls.AppHome),
            EmailVerifyMissingToken => AuthRenderer.VerifyEmail(new VerifyEmailPageModel(token)),
            AuthFailed failed => AuthRenderer.VerifyEmail(new VerifyEmailPageModel(failed.Error.StatusCode is 429 or >= 500 ? token : null, Error: failed.Error)),
        };
    }
}
