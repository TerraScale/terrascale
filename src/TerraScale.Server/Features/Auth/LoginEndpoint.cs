using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class LoginEndpoint(SystemStore systemStore, LocalRateLimiter limiter) : Endpoint<LoginRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/login");
        AllowAnonymous();
        Tags("Auth");
        Summary("Log in");
        Description("Signs in with email and password and returns a session token, also set as the ts_session cookie. Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var outcome = await systemStore.LoginAsync(request, limiter, cancellationToken);
        return outcome switch
        {
            AuthResponse auth => await SignedInAsync(auth, cancellationToken),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_credentials", v.Message),
            AuthThrottled throttled => AuthHttp.Throttled(HttpContext, throttled.RetryAfter),
            AuthBusy busy => AuthHttp.Busy(HttpContext, busy.RetryAfter),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> SignedInAsync(AuthResponse auth, CancellationToken cancellationToken)
    {
        await AuthHttp.RevokePriorSessionAsync(HttpContext, systemStore, auth.Token, cancellationToken);
        AuthHttp.AppendSessionCookie(HttpContext, auth.Token);
        return Results.Json(auth, ServerJson.Options, statusCode: StatusCodes.Status200OK);
    }
}
