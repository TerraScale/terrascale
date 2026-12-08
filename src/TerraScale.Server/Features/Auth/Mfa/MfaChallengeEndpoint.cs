using System.Security.Cryptography;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed class MfaChallengeEndpoint(
    SystemStore systemStore,
    MfaStore mfaStore,
    PlatformBootstrap platformBootstrap,
    LocalRateLimiter limiter,
    AuthLedger ledger,
    TimeProvider timeProvider) : Endpoint<MfaChallengeRequest, IResult>
{
    private const int PerUserChallengeLimitPerMinute = 10;

    private static readonly TimeSpan FactorReplayLifetime = TimeSpan.FromSeconds(90);

    public override void Configure()
    {
        Post("/auth/mfa/challenge");
        AllowAnonymous();
        Tags("Auth");
        Summary("Complete two-factor sign-in");
        Description("Exchanges the challengeToken from POST /auth/login plus a current TOTP code or a single-use recovery code for a session token, also set as the ts_session cookie. Codes cannot be replayed. After 10 consecutive invalid codes the account's two-factor sign-in locks for 15 minutes, doubling per further failure up to 24 hours (429 mfa_locked). Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(MfaChallengeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var challenge = await mfaStore.ReserveChallengeAttemptAsync(request.ChallengeToken, cancellationToken);
        return challenge switch
        {
            MfaChallengeGrant grant => await VerifyAsync(grant, request.Code, cancellationToken),
            MfaChallengeInvalid invalid => InvalidChallenge(invalid.Reason),
            MfaLocked locked => Locked(locked),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> VerifyAsync(MfaChallengeGrant grant, string? code, CancellationToken cancellationToken)
    {
        if (limiter.Acquire($"mfa-user:{grant.UserId}", PerUserChallengeLimitPerMinute) is RateLimitExceeded throttled)
        {
            return AuthHttp.Throttled(HttpContext, throttled.RetryAfter);
        }

        var verified = await mfaStore.VerifyCodeAsync(grant.UserId, code, cancellationToken);
        return verified switch
        {
            MfaVerified factor => await ConsumeAsync(grant, factor, cancellationToken),
            MfaCodeRejected rejected => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_mfa_code", rejected.Reason),
            MfaNotEnabled => InvalidChallenge("Two-factor authentication is no longer enabled. Sign in again."),
            MfaLocked locked => Locked(locked),
            MfaBusy busy => AuthHttp.Throttled(HttpContext, busy.RetryAfter),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private IResult Locked(MfaLocked locked) => AuthHttp.MfaLocked(HttpContext, locked.RetryAt - timeProvider.GetUtcNow());

    private async ValueTask<IResult> ConsumeAsync(MfaChallengeGrant grant, MfaVerified factor, CancellationToken cancellationToken)
    {
        var consumed = await mfaStore.ConsumeChallengeAsync(grant, cancellationToken);
        return consumed switch
        {
            MfaChallengeConsumed done => await RecordAsync(done.UserId, grant.ChallengeId, factor, cancellationToken),
            MfaChallengeInvalid invalid => InvalidChallenge(invalid.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RecordAsync(string userId, string challengeId, MfaVerified factor, CancellationToken cancellationToken)
    {
        var sessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(13));
        var now = timeProvider.GetUtcNow();
        var challengeHash = ledger.TokenKey("mfa-challenge", challengeId);
        var reuse = await ledger.RecordAndCheckAsync(
            [
                new Redemption(RedemptionKind.MfaChallenge, challengeHash, userId, sessionId, null, now.Add(MfaStore.ChallengeLifetime)),
                new Redemption(RedemptionKind.MfaFactor, ledger.TokenKey("mfa-factor", factor.Factor), userId, sessionId, null, factor.UsedRecoveryCode ? AuthLedger.NeverExpires : now.Add(FactorReplayLifetime)),
            ],
            cancellationToken);
        return reuse switch
        {
            SingleRedemption => await IssueAsync(userId, sessionId, cancellationToken),
            ReuseDetected => InvalidChallenge("This sign-in challenge or code was already used; every sign-in made with it was revoked. Sign in again."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> IssueAsync(string userId, string sessionId, CancellationToken cancellationToken)
    {
        var issued = await systemStore.IssueSessionForUserAsync(userId, sessionId, cancellationToken);
        return issued switch
        {
            AuthResponse auth => await CompleteSignInAsync(auth, cancellationToken),
            UserNotFound => InvalidChallenge("The account no longer exists."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CompleteSignInAsync(AuthResponse auth, CancellationToken cancellationToken)
    {
        await platformBootstrap.EnsureForUserIfOwnerAsync(auth.User, cancellationToken);
        return await AuthHttp.SignedInAsync(HttpContext, systemStore, auth, cancellationToken);
    }

    private static IResult InvalidChallenge(string reason) =>
        RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_mfa_challenge", reason);
}
