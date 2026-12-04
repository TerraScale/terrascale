using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

public sealed class RegisterSubmitEndpoint(DashboardSdkFactory sdk, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.Register);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthPages.NextFrom(HttpContext, form);
        var name = form["name"];
        var email = form["email"];
        var password = form.Raw("password");
        if (name.Length == 0 || email.Length == 0 || password.Length == 0)
        {
            return AuthPages.Register(options, next, name, email, AuthPages.Missing("Enter your name, email and a password."));
        }

        var outcome = await sdk.Anonymous(HttpContext).Auth.RegisterAsync(email, password, name, cancellationToken);
        return outcome switch
        {
            AuthResponse registered => Complete(registered, next),
            ApiFailure failure => AuthPages.Register(options, next, name, email, DashboardErrorMapper.Map(failure)),
        };
    }

    private IResult Complete(AuthResponse registered, string next)
    {
        DashboardSession.SignIn(HttpContext, registered.Token);
        return AuthPages.SeeOther(next);
    }
}
