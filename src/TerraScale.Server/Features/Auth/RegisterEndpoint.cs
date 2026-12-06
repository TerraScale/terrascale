using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class RegisterEndpoint(SystemStore systemStore) : Endpoint<RegisterRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/register");
        AllowAnonymous();
        Tags("Auth");
        Summary("Register account");
        Description("Creates a user account and returns a session token, also set as the ts_session cookie. Rate limited.");
        Produces<AuthResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var outcome = await systemStore.RegisterAsync(request, cancellationToken);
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
        return Results.Json(auth, ServerJson.Options, statusCode: StatusCodes.Status201Created);
    }
}
