using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed class MfaChallengeEndpoint(SystemStore systemStore, MfaStore mfaStore) : Endpoint<MfaChallengeRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/mfa/challenge");
        AllowAnonymous();
        Tags("Auth");
        Summary("Complete two-factor sign-in");
        Description("Exchanges the challengeToken from POST /auth/login plus a current TOTP code or a single-use recovery code for a session token, also set as the ts_session cookie. Codes cannot be replayed. Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(MfaChallengeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var challenge = await mfaStore.FindChallengeAsync(request.ChallengeToken, cancellationToken);
        return challenge switch
        {
            MfaChallengeGrant grant => await VerifyAsync(grant, request.Code, cancellationToken),
            MfaChallengeInvalid invalid => InvalidChallenge(invalid.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> VerifyAsync(MfaChallengeGrant grant, string? code, CancellationToken cancellationToken)
    {
        var verified = await mfaStore.VerifyCodeAsync(grant.UserId, code, cancellationToken);
        return verified switch
        {
            MfaVerified => await ConsumeAsync(grant, cancellationToken),
            MfaCodeRejected rejected => await RejectAsync(grant, rejected, cancellationToken),
            MfaNotEnabled => InvalidChallenge("Two-factor authentication is no longer enabled. Sign in again."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> RejectAsync(MfaChallengeGrant grant, MfaCodeRejected rejected, CancellationToken cancellationToken)
    {
        await mfaStore.RecordChallengeFailureAsync(grant, cancellationToken);
        return RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_mfa_code", rejected.Reason);
    }

    private async ValueTask<IResult> ConsumeAsync(MfaChallengeGrant grant, CancellationToken cancellationToken)
    {
        var consumed = await mfaStore.ConsumeChallengeAsync(grant, cancellationToken);
        return consumed switch
        {
            MfaChallengeConsumed done => await IssueAsync(done.UserId, cancellationToken),
            MfaChallengeInvalid invalid => InvalidChallenge(invalid.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> IssueAsync(string userId, CancellationToken cancellationToken)
    {
        var issued = await systemStore.IssueSessionForUserAsync(userId, cancellationToken);
        return issued switch
        {
            AuthResponse auth => await AuthHttp.SignedInAsync(HttpContext, systemStore, auth, cancellationToken),
            UserNotFound => InvalidChallenge("The account no longer exists."),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private static IResult InvalidChallenge(string reason) =>
        RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_mfa_challenge", reason);
}
