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

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var token = DashboardUrls.Query(HttpContext, "token").Trim();
        if (token.Length != 43 || !token.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            token = string.Empty;
        }

        var next = token.Length == 0 ? AuthRequest.NextFrom(HttpContext)
            : Guid.TryParseExact(DashboardUrls.Query(HttpContext, "flow"), "N", out var flow)
                ? DashboardCookies.ResetNext(HttpContext, flow)
                : DashboardUrls.AppHome;
        return ValueTask.FromResult(AuthRenderer.ResetPassword(new ResetPasswordPageModel(
            token, next, Done: token.Length == 0 && AuthPageState.Read(HttpContext, DashboardUrls.ResetPassword) is not null,
            EndsKeys: AuthRequest.EndsKeys(DashboardUrls.Query(HttpContext, AuthRequest.EndsKeysField)))));
    }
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
        var next = AuthRequest.NextFrom(HttpContext, form);
        var token = form["token"].Trim();
        var endsKeys = AuthRequest.EndsKeys(form[AuthRequest.EndsKeysField]);
        var outcome = await AuthViewModel.ResetPasswordAsync(
            sdk.Anonymous(HttpContext),
            token,
            form.Raw("password"),
            form.Raw("confirm"),
            cancellationToken);
        return outcome switch
        {
            PasswordResetDone => Completed(next),
            PasswordResetMissingToken => AuthRenderer.ResetPassword(new ResetPasswordPageModel(token, next)),
            AuthFieldsWrong wrong => AuthRenderer.ResetPassword(new ResetPasswordPageModel(token, next, Fields: wrong.Fields, EndsKeys: endsKeys)),
            AuthFailed failed => AuthRenderer.ResetPassword(new ResetPasswordPageModel(
                failed.Error.Code == ApiErrorCodes.InvalidToken ? null : token, next,
                Error: failed.Error,
                EndsKeys: endsKeys)),
        };
    }

    private IResult Completed(string next)
    {
        DashboardSession.SignOut(HttpContext);
        return new AuthPageState().Redirect(HttpContext, DashboardUrls.ResetPassword, next);
    }
}
