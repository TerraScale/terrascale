using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class ResetPasswordPageEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.ResetPassword);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(AuthRenderer.ResetPassword(new ResetPasswordPageModel(DashboardUrls.Query(HttpContext, "token"))));
}

public sealed class ResetPasswordSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.ResetPassword);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var token = form["token"].Trim();
        var outcome = await AuthViewModel.ResetPasswordAsync(
            sdk.Anonymous(HttpContext),
            token,
            form.Raw("password"),
            form.Raw("confirm"),
            cancellationToken);
        return outcome switch
        {
            PasswordResetDone => Completed(),
            PasswordResetMissingToken => AuthRenderer.ResetPassword(new ResetPasswordPageModel(token)),
            AuthFailed failed => AuthRenderer.ResetPassword(new ResetPasswordPageModel(
                failed.Error.Code == ApiErrorCodes.InvalidToken ? null : token,
                Error: failed.Error)),
        };
    }

    private IResult Completed()
    {
        DashboardSession.SignOut(HttpContext);
        return AuthRenderer.ResetPassword(new ResetPasswordPageModel(Token: null, Done: true));
    }
}
