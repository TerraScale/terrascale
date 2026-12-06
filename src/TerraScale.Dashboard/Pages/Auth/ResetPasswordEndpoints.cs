using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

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
        ValueTask.FromResult(AuthPages.ResetPassword(DashboardUrls.Query(HttpContext, "token")));
}

public sealed class ResetPasswordSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public const int MinPasswordLength = 8;
    public const int MaxPasswordLength = 256;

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
        var password = form.Raw("password");
        if (token.Length == 0)
        {
            return AuthPages.ResetPassword(token);
        }

        if (password.Length is < MinPasswordLength or > MaxPasswordLength)
        {
            return AuthPages.ResetPassword(token, error: AuthPages.Missing($"New passwords use {MinPasswordLength} to {MaxPasswordLength} characters."));
        }

        if (!string.Equals(password, form.Raw("confirm"), StringComparison.Ordinal))
        {
            return AuthPages.ResetPassword(token, error: AuthPages.Missing("The new password and its confirmation do not match."));
        }

        var outcome = await sdk.Anonymous(HttpContext).Auth.ResetPasswordAsync(token, password, cancellationToken);
        return outcome switch
        {
            PasswordResetResponse => Completed(),
            ApiFailure failure => AuthPages.ResetPassword(token, error: DashboardErrorMapper.Map(failure)),
        };
    }

    private IResult Completed()
    {
        DashboardSession.SignOut(HttpContext);
        return AuthPages.ResetPassword(token: null, done: true);
    }
}
