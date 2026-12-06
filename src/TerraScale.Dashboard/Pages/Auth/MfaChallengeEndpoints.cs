using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth;

public sealed class MfaChallengePageEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.LoginMfa);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var next = AuthPages.NextFrom(HttpContext);
        return ValueTask.FromResult(DashboardCookies.Read(HttpContext, DashboardCookies.MfaChallenge) is null
            ? AuthPages.SeeOther(DashboardUrls.WithNext(DashboardUrls.Login, next))
            : AuthPages.MfaChallenge(next));
    }
}

public sealed class MfaChallengeSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.LoginMfa);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthPages.NextFrom(HttpContext, form);
        if (DashboardCookies.Read(HttpContext, DashboardCookies.MfaChallenge) is not { } challengeToken)
        {
            return AuthPages.SeeOther(DashboardUrls.WithNext(DashboardUrls.Login, next));
        }

        var code = form["code"].Trim();
        if (code.Length == 0)
        {
            return AuthPages.MfaChallenge(next, AuthPages.Missing("Enter your authenticator code or a recovery code."));
        }

        var outcome = await sdk.Anonymous(HttpContext).Auth.CompleteMfaChallengeAsync(challengeToken, code, cancellationToken);
        return outcome switch
        {
            AuthResponse signedIn => Complete(signedIn, next),
            ApiFailure failure => Failed(failure, next),
        };
    }

    private IResult Complete(AuthResponse signedIn, string next)
    {
        DashboardCookies.ClearMfaChallenge(HttpContext);
        DashboardSession.SignIn(HttpContext, signedIn.Token);
        return AuthPages.SeeOther(next);
    }

    private IResult Failed(ApiFailure failure, string next)
    {
        if (failure is Unauthorized { Code: ApiErrorCodes.InvalidMfaChallenge } expired)
        {
            DashboardCookies.ClearMfaChallenge(HttpContext);
            return AuthPages.MfaChallenge(next, DashboardErrorMapper.Map(failure) with { Title = "Sign in again", Message = expired.Message });
        }

        return AuthPages.MfaChallenge(next, DashboardErrorMapper.Map(failure));
    }
}
