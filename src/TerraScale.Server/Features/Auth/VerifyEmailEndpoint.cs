using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class VerifyEmailEndpoint(AuthStore authStore) : Endpoint<VerifyEmailRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/verify-email");
        AllowAnonymous();
        Tags("Auth");
        Summary("Verify email address");
        Description("Consumes the single-use token from a verification email and marks the account's email address as verified, which also lets the account link Google or GitHub sign-in for the same address. Tokens expire after 24 hours. Rate limited.");
        Produces<EmailVerifiedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(VerifyEmailRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var outcome = await authStore.VerifyEmailAsync(request.Token, cancellationToken);
        return outcome switch
        {
            EmailVerificationConsumed => Results.Json(new EmailVerifiedResponse(true), ServerJson.Options),
            MailTokenInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_token", invalid.Reason),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }
}
