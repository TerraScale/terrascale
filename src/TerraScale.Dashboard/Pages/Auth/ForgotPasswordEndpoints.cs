using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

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
        ValueTask.FromResult(AuthPages.ForgotPassword(DashboardUrls.Query(HttpContext, "email")));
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
        var email = form["email"].Trim();
        if (email.Length == 0)
        {
            return AuthPages.ForgotPassword(email, error: AuthPages.Missing("Enter the email address of your account."));
        }

        var outcome = await sdk.Anonymous(HttpContext).Auth.ForgotPasswordAsync(email, cancellationToken);
        return outcome switch
        {
            ForgotPasswordResponse accepted => AuthPages.ForgotPassword(email, accepted.Message),
            ApiFailure failure => AuthPages.ForgotPassword(email, error: DashboardErrorMapper.Map(failure)),
        };
    }
}
