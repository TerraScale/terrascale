using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

public sealed class LoginSubmitEndpoint(DashboardSdkFactory sdk, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.Login);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthPages.NextFrom(HttpContext, form);
        var email = form["email"];
        var password = form.Raw("password");
        if (email.Length == 0 || password.Length == 0)
        {
            return AuthPages.Login(options, next, email, AuthPages.Missing("Enter your email and password."));
        }

        var outcome = await sdk.Anonymous(HttpContext).Auth.LoginAsync(email, password, cancellationToken);
        return outcome switch
        {
            AuthResponse signedIn => Complete(signedIn, next),
            MfaChallengeRequired challenge => RequireMfa(challenge, next),
            ApiFailure failure => AuthPages.Login(options, next, email, DashboardErrorMapper.Map(failure)),
        };
    }

    private IResult RequireMfa(MfaChallengeRequired challenge, string next)
    {
        DashboardCookies.SetMfaChallenge(HttpContext, challenge.ChallengeToken);
        return AuthPages.SeeOther(DashboardUrls.WithNext(DashboardUrls.LoginMfa, next));
    }

    private IResult Complete(AuthResponse signedIn, string next)
    {
        DashboardSession.SignIn(HttpContext, signedIn.Token);
        return AuthPages.SeeOther(next);
    }
}
