using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class LoginEndpoint(SystemStore systemStore) : Endpoint<LoginRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/login");
        AllowAnonymous();
        Tags("Auth");
        Produces<AuthResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
    }

    public override async ValueTask<IResult> HandleAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        var outcome = await systemStore.LoginAsync(request, cancellationToken);
        return outcome switch
        {
            AuthResponse auth => WriteSessionCookie(auth),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "invalid_credentials", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult WriteSessionCookie(AuthResponse auth)
    {
        HttpContext.Response.Cookies.Append(RequestAuth.SessionCookieName, auth.Token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = HttpContext.Request.IsHttps,
            Path = "/",
            MaxAge = TimeSpan.FromDays(30),
        });
        return Results.Json(auth, ServerJsonContext.Default.AuthResponse, statusCode: StatusCodes.Status200OK);
    }
}
