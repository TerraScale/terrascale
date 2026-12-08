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
        Description("Signs in with email and password and returns a session token, also set as the ts_session cookie. When two-factor authentication is enabled no session is issued; the response is { mfaRequired: true, challengeToken } and sign-in finishes at POST /auth/mfa/challenge. After 10 consecutive wrong passwords the account locks for 15 minutes, doubling per further failure up to 24 hours (429 account_locked with Retry-After). An email address without an account answers like an account with the same history, 401 invalid_credentials and then 429 account_locked on the same schedule; that limit is kept in memory on each node, so it is per node, ends when the node restarts, and a password reset or change clears it for that address. When the server cannot read or record failed attempts it answers 503 auth_busy with Retry-After whether or not the password was right and whether or not the address has an account, admits no sign-in until it can record again, and still counts the attempt toward the lock on that node. Rate limited per email address as well.");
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
        var issued = await systemStore.IssueSessionAsync(user, cancellationToken);
        return issued switch
        {
            AuthResponse auth => await AuthHttp.SignedInAsync(HttpContext, systemStore, auth, cancellationToken),
            SystemStorageError => Unavailable(),
        };
    }

    private IResult Unavailable() => AuthHttp.Busy(HttpContext, AuthFailures.UnrecordedRetryAfter);
}
