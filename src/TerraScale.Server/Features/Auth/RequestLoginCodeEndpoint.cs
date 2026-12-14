using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed partial class RequestLoginCodeEndpoint(
    AuthPageStore pages,
    AuthStore authStore,
    AuthEmailService emails,
    TimeProvider timeProvider,
    ILogger<RequestLoginCodeEndpoint> logger) : Endpoint<LoginCodeRequest, IResult>
{
    public const int PerEmailWindowLimit = 5;
    public static readonly TimeSpan PerEmailWindow = TimeSpan.FromHours(1);
    public const string AcceptedMessage = "If an account exists for that email, a 6-digit sign-in code has been sent.";

    private static readonly AuthEmailWindow Requests = new(PerEmailWindowLimit, PerEmailWindow);

    public override void Configure()
    {
        Post("/auth/login/code");
        AllowAnonymous();
        Tags("Auth");
        Summary("Request email sign-in code");
        Description("Emails a single-use 6-digit sign-in code that expires after 30 minutes to the account with this address. Any prior unused code for the account is replaced. Always returns 202 with the same body whether or not an account exists, so the response never reveals which addresses are registered. Rate limited per client and per email address.");
        Produces<LoginCodeRequestedResponse>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(LoginCodeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (await pages.PlatformMethodBlockedAsync(AuthMethods.EmailCodeKey, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        if (AccountRules.NormalizeEmail(request.Email) is { } email
            && emails.IsEnabled
            && Requests.TryAcquire(email, timeProvider.GetUtcNow()))
        {
            await SendIfRegisteredAsync(email, cancellationToken);
        }

        return Results.Json(new LoginCodeRequestedResponse(true, AcceptedMessage), ServerJson.Options, statusCode: StatusCodes.Status202Accepted);
    }

    private async ValueTask SendIfRegisteredAsync(string email, CancellationToken cancellationToken)
    {
        var lookup = await authStore.FindUserByEmailAsync(email, cancellationToken);
        switch (lookup)
        {
            case UserInfo user:
                Report(await emails.SendLoginCodeAsync(user, cancellationToken));
                break;
            case UserNotFound:
                break;
            case SystemStorageError failure:
                LogSendFailed(logger, failure.Message);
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
                LogSendFailed(logger, unavailable.Reason);
                break;
            case SystemStorageError failure:
                LogSendFailed(logger, failure.Message);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Email sign-in code was not queued: {Reason}")]
    private static partial void LogSendFailed(ILogger logger, string reason);
}
