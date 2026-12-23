using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class LoginEndpoint(
    SystemStore systemStore,
    MfaStore mfaStore,
    PlatformBootstrap platformBootstrap,
    LocalRateLimiter limiter,
    TimeProvider timeProvider) : Endpoint<LoginRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/login");
        AllowAnonymous();
        Tags("Auth");
        Summary("Log in");
        Description("Signs in with email and password. Returns a session or a two-factor challenge. Complete the challenge at POST /auth/mfa/challenge. Repeated unsuccessful attempts may lock sign-in temporarily. Respect Retry-After on 429 and 503 responses.");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var outcome = await systemStore.VerifyLoginAsync(request, limiter, cancellationToken);
        return outcome switch
        {
            UserInfo user => await ContinueAsync(user, cancellationToken),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_credentials", v.Message),
            AuthThrottled throttled => AuthHttp.Throttled(HttpContext, throttled.RetryAfter),
            AccountLocked locked => AuthHttp.AccountLocked(HttpContext, locked.RetryAt - timeProvider.GetUtcNow()),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> ContinueAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var enabled = await mfaStore.IsEnabledAsync(user.Id, cancellationToken);
        return enabled switch
        {
            bool required when required => await ChallengeAsync(user, cancellationToken),
            bool => await SignInAsync(user, cancellationToken),
            SystemStorageError => Unavailable(),
        };
    }

    private async ValueTask<IResult> ChallengeAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var challenge = await mfaStore.CreateChallengeAsync(user.Id, cancellationToken);
        return challenge switch
        {
            IssuedMfaChallenge issued => Results.Json(new MfaRequiredResponse(true, issued.ChallengeToken), ServerJson.Options),
            SystemStorageError => Unavailable(),
        };
    }

    private async ValueTask<IResult> SignInAsync(UserInfo user, CancellationToken cancellationToken)
    {
        await platformBootstrap.EnsureForUserIfOwnerAsync(user, cancellationToken);
        var issued = await systemStore.IssueSessionAsync(user, AuthHttp.SignInClientOf(HttpContext), cancellationToken);
        return issued switch
        {
            AuthResponse auth => await AuthHttp.SignedInAsync(HttpContext, systemStore, auth, cancellationToken),
            SystemStorageError => Unavailable(),
        };
    }

    private IResult Unavailable() => AuthHttp.Busy(HttpContext, AuthFailures.UnrecordedRetryAfter);
}
