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
        Produces<AuthResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        var outcome = await systemStore.RegisterAsync(request, cancellationToken);
        return outcome switch
        {
            AuthResponse auth => WriteSessionCookie(auth, StatusCodes.Status201Created),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult WriteSessionCookie(AuthResponse auth, int statusCode)
    {
        HttpContext.Response.Cookies.Append(RequestAuth.SessionCookieName, auth.Token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = HttpContext.Request.IsHttps,
            Path = "/",
            MaxAge = TimeSpan.FromDays(30),
        });
        return Results.Json(auth, ServerJsonContext.Default.AuthResponse, statusCode: statusCode);
    }
}
