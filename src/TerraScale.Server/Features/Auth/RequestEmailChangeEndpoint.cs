using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class RequestEmailChangeEndpoint(
    RequestAuth auth,
    AccountStepUp stepUp,
    AuthStore authStore,
    AuthEmailService emails,
    LocalRateLimiter limiter,
    TimeProvider timeProvider) : Endpoint<EmailChangeRequest, IResult>
{
    public const int PerUserLimitPerMinute = 3;

    public override void Configure()
    {
        Post("/auth/email-change");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Request email address change");
        Description("Starts a verified sign-in email change. Sends a 6-digit single-use confirmation code (valid for 10 minutes) to the new address and a security notice to the current address. " + AccountStepUpHttp.Summary);
        Produces<EmailChangePendingResponse>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(EmailChangeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return AccountStepUpHttp.WithStepUpAsync(
            auth,
            stepUp,
            timeProvider,
            HttpContext,
            new AccountStepUpRequest(request.Password, request.Code),
            user => IssueAsync(user, request.NewEmail, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> IssueAsync(AuthenticatedUser user, string newEmail, CancellationToken cancellationToken)
    {
        if (limiter.Acquire($"email-change:{user.UserId}", PerUserLimitPerMinute) is RateLimitExceeded denied)
        {
            return AuthHttp.Throttled(HttpContext, denied.RetryAfter);
        }

        if (!emails.IsEnabled)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "email_unavailable", "Email delivery is not configured on this server.");
        }

        var loaded = await authStore.GetUserByIdAsync(user.UserId, cancellationToken);
        return loaded switch
        {
            UserInfo info => await CreateAndEmailAsync(info, newEmail, cancellationToken),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CreateAndEmailAsync(UserInfo user, string newEmail, CancellationToken cancellationToken)
    {
        var issued = await authStore.IssueEmailChangeAsync(user, newEmail, cancellationToken);
        return issued switch
        {
            IssuedEmailChange change => await DeliverAsync(user, change, cancellationToken),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "email_in_use", c.Message),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> DeliverAsync(UserInfo user, IssuedEmailChange change, CancellationToken cancellationToken)
    {
        var sent = await emails.SendEmailChangeAsync(user, change.NewEmail, change.Code, change.ExpiresAt, cancellationToken);
        return sent switch
        {
            AuthEmailQueued => Results.Json(
                new EmailChangePendingResponse(true, change.NewEmail, change.ExpiresAt),
                ServerJson.Options,
                statusCode: StatusCodes.Status202Accepted),
            AuthEmailUnavailable unavailable => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "email_unavailable", unavailable.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
