using TerraScale.Endpoints;
using TerraScale.Ui.Runtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class ForgotPasswordEndpoint(
    AuthStore authStore,
    AuthEmailService emails,
    TimeProvider timeProvider,
    ILogger<ForgotPasswordEndpoint> logger) : Endpoint<ForgotPasswordRequest, IResult>
{
    public const int PerEmailWindowLimit = 3;
    public static readonly TimeSpan PerEmailWindow = TimeSpan.FromMinutes(15);
    public const string AcceptedMessage = "If an account exists for that email, a password reset link has been sent.";

    private static readonly AuthEmailWindow Requests = new(PerEmailWindowLimit, PerEmailWindow);

    public override void Configure()
    {
        Post("/auth/forgot-password");
        AllowAnonymous();
        Tags("Auth");
        Summary("Request password reset");
        Description("Emails a single-use password reset link that expires after 1 hour to the account with this address. Prior unused links stay valid until redeemed or expired so repeated requests cannot lock out recovery; redeeming any link revokes all remaining links and sessions. Always returns 202 with the same body whether or not an account exists, so the response never reveals which addresses are registered. Rate limited per client and per email address.");
        Produces<ForgotPasswordResponse>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (AccountRules.NormalizeEmail(request.Email) is { } email
            && emails.IsEnabled
            && Requests.TryAcquire(email, timeProvider.GetUtcNow()))
        {
            await SendIfRegisteredAsync(email, cancellationToken);
        }

        return Results.Json(new ForgotPasswordResponse(true, AcceptedMessage), ServerJson.Options, statusCode: StatusCodes.Status202Accepted);
    }

    private async ValueTask SendIfRegisteredAsync(string email, CancellationToken cancellationToken)
    {
        var lookup = await authStore.FindUserByEmailAsync(email, cancellationToken);
        switch (lookup)
        {
            case UserInfo user:
                Guid? flow = HttpContext.RequestServices.GetService<DashboardOptions>() is { } dashboard
                    && dashboard.IsConsoleInternal(HttpContext)
                    && Guid.TryParseExact(HttpContext.Request.Headers[DashboardSdkFactory.EmailFlowHeader].ToString(), "N", out var id)
                        ? id
                        : null;
                Report(await emails.SendPasswordResetAsync(user, flow, cancellationToken));
                break;
            case UserNotFound:
                break;
            case SystemStorageError failure:
                LogResetFailed(logger, failure.Message);
                break;
        }
    }

    private void Report(AuthEmailOutcome outcome)
    {
        switch (outcome)
        {
            case AuthEmailQueued:
                break;
            case AuthEmailUnavailable unavailable:
                LogResetFailed(logger, unavailable.Reason);
                break;
            case SystemStorageError failure:
                LogResetFailed(logger, failure.Message);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Password reset email was not queued: {Reason}")]
    private static partial void LogResetFailed(ILogger logger, string reason);
}
