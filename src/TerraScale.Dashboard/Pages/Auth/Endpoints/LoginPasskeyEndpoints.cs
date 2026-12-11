using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed record DashboardPasskeyVerifyRequest(
    string? Next,
    string ChallengeId,
    string CredentialId,
    string ClientDataJson,
    string AuthenticatorData,
    string Signature,
    string? UserHandle = null);

public sealed record DashboardPasskeyRedirectResponse(string Redirect);

public sealed record DashboardPasskeyErrorResponse(string Code, string Message);

public sealed class LoginPasskeyOptionsEndpoint(DashboardSdkFactory sdk) : Endpoint<PasskeyLoginOptionsRequest, IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.LoginPasskeyOptions);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(PasskeyLoginOptionsRequest request, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var outcome = await sdk.Anonymous(HttpContext).Auth.BeginPasskeyLoginAsync(request.Email, cancellationToken);
        return outcome switch
        {
            PasskeyLoginOptionsResponse options => Results.Json(options),
            ApiFailure failure => Results.Json(
                new DashboardPasskeyErrorResponse(DashboardErrorMapper.Map(failure).Code ?? "error", DashboardErrorMapper.Map(failure).Message),
                statusCode: DashboardErrorMapper.Map(failure).StatusCode),
        };
    }
}

public sealed class LoginPasskeyVerifyEndpoint(DashboardSdkFactory sdk) : Endpoint<DashboardPasskeyVerifyRequest, IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.LoginPasskeyVerify);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(DashboardPasskeyVerifyRequest request, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var next = DashboardUrls.SafeNext(request.Next);
        var verify = new PasskeyLoginVerifyRequest(
            request.ChallengeId,
            request.CredentialId,
            request.ClientDataJson,
            request.AuthenticatorData,
            request.Signature,
            request.UserHandle);
        var outcome = await sdk.Anonymous(HttpContext).Auth.CompletePasskeyLoginAsync(verify, cancellationToken);
        return outcome switch
        {
            AuthResponse signedIn => SignIn(signedIn.Token, next),
            MfaChallengeRequired challenge => RequireMfa(challenge.ChallengeToken, next),
            ApiFailure failure => Fail(failure),
        };
    }

    private IResult SignIn(string token, string next)
    {
        DashboardSession.SignIn(HttpContext, token);
        return Results.Json(new DashboardPasskeyRedirectResponse(next));
    }

    private IResult RequireMfa(string challengeToken, string next)
    {
        DashboardCookies.SetMfaChallenge(HttpContext, challengeToken);
        return Results.Json(new DashboardPasskeyRedirectResponse(DashboardUrls.WithNext(DashboardUrls.LoginMfa, next)));
    }

    private static IResult Fail(ApiFailure failure)
    {
        var mapped = DashboardErrorMapper.Map(failure);
        return Results.Json(new DashboardPasskeyErrorResponse(mapped.Code ?? "invalid_passkey", mapped.Message), statusCode: mapped.StatusCode);
    }
}
