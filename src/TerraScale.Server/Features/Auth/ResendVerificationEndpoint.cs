using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ResendVerificationEndpoint(RequestAuth auth, AuthStore authStore, AuthEmailService emails, LocalRateLimiter limiter)
    : EndpointWithoutRequest<IResult>
{
    public const int PerUserLimitPerMinute = 3;

    public override void Configure()
    {
        Post("/auth/resend-verification");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Resend verification email");
        Description("Sends a new email verification link to the signed-in user's address and invalidates earlier unused links. Returns 200 with alreadyVerified when the address is already verified, and 503 feature_unavailable when the node has no email delivery configured. Requires a user session. Rate limited per user and per client.");
        Produces<ResendVerificationResponse>(StatusCodes.Status200OK);
        Produces<ResendVerificationResponse>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ResendAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ResendAsync(AuthenticatedUser caller, CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetUserByIdAsync(caller.UserId, cancellationToken);
        return lookup switch
        {
            UserInfo { EmailVerified: true } => Results.Json(new ResendVerificationResponse(false, true), ServerJson.Options),
            UserInfo user => await SendAsync(user, cancellationToken),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> SendAsync(UserInfo user, CancellationToken cancellationToken)
    {
        if (!emails.IsEnabled)
        {
            return Unavailable("Email delivery is not configured on this node.");
        }

        var decision = limiter.Acquire($"verify-resend:{user.Id}", PerUserLimitPerMinute);
        if (decision is RateLimitExceeded exceeded)
        {
            return AuthHttp.TooManyEmails(HttpContext, exceeded.RetryAfter);
        }

        var sent = await emails.SendVerificationAsync(user, cancellationToken);
        return sent switch
        {
            AuthEmailQueued => Results.Json(new ResendVerificationResponse(true, false), ServerJson.Options, statusCode: StatusCodes.Status202Accepted),
            AuthEmailUnavailable unavailable => Unavailable(unavailable.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private static IResult Unavailable(string reason) =>
        RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "feature_unavailable", reason);
}
