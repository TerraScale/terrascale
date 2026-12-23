using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class RegisterEndpoint(
    SystemStore systemStore,
    FeatureGateStore features,
    DeletedAccounts deletedAccounts,
    AuthEmailService emails,
    PlatformBootstrap platformBootstrap,
    ILogger<RegisterEndpoint> logger)
    : Endpoint<RegisterRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/register");
        AllowAnonymous();
        Tags("Auth");
        Summary("Register account");
        Description("Creates a user account and returns a session token, also set as the ts_session cookie. When email verification is available, a verification link that expires after 24 hours is emailed to the address. Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return await PlatformFeatures.RunAsync(features, PlatformFeatures.Signups, null, () => RegisterAsync(request, cancellationToken), cancellationToken);
    }

    private async ValueTask<IResult> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        var outcome = await systemStore.RegisterAsync(request, AuthHttp.SignInClientOf(HttpContext), cancellationToken);
        return outcome switch
        {
            AuthResponse auth => await SignedInAsync(auth, cancellationToken),
            SystemConflict c => await ReclaimDeletedEmailAsync(request, c, cancellationToken),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ReclaimDeletedEmailAsync(RegisterRequest request, SystemConflict conflict, CancellationToken cancellationToken)
    {
        var reclaimed = await deletedAccounts.ReclaimEmailAsync(AccountRules.NormalizeEmail(request.Email), cancellationToken);
        return reclaimed switch
        {
            bool erased when erased => await RegisterAgainAsync(request, cancellationToken),
            bool => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> RegisterAgainAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        var outcome = await systemStore.RegisterAsync(request, AuthHttp.SignInClientOf(HttpContext), cancellationToken);
        return outcome switch
        {
            AuthResponse auth => await SignedInAsync(auth, cancellationToken),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> SignedInAsync(AuthResponse auth, CancellationToken cancellationToken)
    {
        await AuthHttp.RevokePriorSessionAsync(HttpContext, systemStore, auth.Token, cancellationToken);
        AuthHttp.AppendSessionCookie(HttpContext, auth.Token);
        await SendVerificationAsync(auth.User, cancellationToken);
        await platformBootstrap.EnsureForUserIfOwnerAsync(auth.User, cancellationToken);
        return Results.Json(auth, ServerJson.Options, statusCode: StatusCodes.Status201Created);
    }

    private async ValueTask SendVerificationAsync(UserInfo user, CancellationToken cancellationToken)
    {
        if (!emails.IsEnabled)
        {
            return;
        }

        var sent = await emails.SendVerificationAsync(user, cancellationToken);
        switch (sent)
        {
            case AuthEmailQueued:
                break;
            case AuthEmailUnavailable unavailable:
                LogVerificationFailed(logger, unavailable.Reason);
                break;
            case SystemStorageError failure:
                LogVerificationFailed(logger, failure.Message);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Verification email was not queued after registration: {Reason}")]
    private static partial void LogVerificationFailed(ILogger logger, string reason);
}
