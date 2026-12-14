using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class ForgotPasswordPageEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.ForgotPassword);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(AuthRenderer.ForgotPassword(new ForgotPasswordPageModel(AuthRequest.NextFrom(HttpContext), DashboardUrls.Query(HttpContext, "email"))));
}

public sealed class ForgotPasswordSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.ForgotPassword);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthRequest.NextFrom(HttpContext, form);
        var email = form["email"].Trim();
        if (form["step"] == "prepare")
        {
            return AuthRenderer.ForgotPassword(new ForgotPasswordPageModel(next, email));
        }
        var outcome = await AuthViewModel.ForgotPasswordAsync(sdk.Anonymous(HttpContext), email, cancellationToken);
        return outcome switch
        {
            ForgotPasswordSent sent => AuthRenderer.ForgotPassword(new ForgotPasswordPageModel(next, email, sent.Message)),
            AuthFailed failed => AuthRenderer.ForgotPassword(new ForgotPasswordPageModel(next, email, Error: failed.Error)),
        };
    }
}
