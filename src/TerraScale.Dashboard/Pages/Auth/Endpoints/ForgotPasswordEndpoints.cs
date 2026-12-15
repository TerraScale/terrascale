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

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var result = AuthPageState.Read(HttpContext, DashboardUrls.ForgotPassword);
        return ValueTask.FromResult(AuthRenderer.ForgotPassword(new ForgotPasswordPageModel(
            AuthRequest.NextFrom(HttpContext), result?.Email, result?.Sent)));
    }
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
        var flow = next == DashboardUrls.AppHome ? Guid.Empty : Guid.NewGuid();
        var client = flow == Guid.Empty ? sdk.Anonymous(HttpContext) : sdk.ForEmailFlow(HttpContext, flow);
        var outcome = await AuthViewModel.ForgotPasswordAsync(client, email, cancellationToken);
        if (outcome is ForgotPasswordSent && flow != Guid.Empty)
        {
            DashboardCookies.SetEmailNext(HttpContext, flow, next, reset: true);
        }

        return outcome switch
        {
            ForgotPasswordSent sent => new AuthPageState(email, sent.Message).Redirect(HttpContext, DashboardUrls.ForgotPassword, next),
            AuthFailed failed => AuthRenderer.ForgotPassword(new ForgotPasswordPageModel(next, email, Error: failed.Error)),
        };
    }
}
