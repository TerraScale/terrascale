using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed class RequestMagicLinkEndpoint(
    AuthPageStore pages,
    AuthEmailService emails,
    AuthEmailRequests requests,
    TimeProvider timeProvider) : Endpoint<MagicLinkRequest, IResult>
{
    public const int PerEmailWindowLimit = 5;
    public static readonly TimeSpan PerEmailWindow = TimeSpan.FromHours(1);
    public const string AcceptedMessage = "If an account exists for that email, a sign-in link has been sent.";

    private static readonly AuthEmailWindow Requests = new(PerEmailWindowLimit, PerEmailWindow);

    public override void Configure()
    {
        Post("/auth/login/magic");
        AllowAnonymous();
        Tags("Auth");
        Summary("Request magic sign-in link");
        Description("Emails a single-use magic sign-in link that expires after 10 minutes to the account with this address. Any prior unused link for the account is replaced. Always returns 202 with the same body whether or not an account exists, so the response never reveals which addresses are registered. Rate limited per client and per email address.");
        Produces<MagicLinkRequestedResponse>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(MagicLinkRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (await pages.PlatformMethodBlockedAsync(AuthMethods.MagicLinkKey, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        if (AccountRules.NormalizeEmail(request.Email) is { } email
            && emails.IsEnabled
            && Requests.TryAcquire(email, timeProvider.GetUtcNow()))
        {
            requests.Add(AuthEmailKind.SignInLink, email, AuthHttp.ConsoleEmailFlow(HttpContext), HttpContext.Response);
        }

        return Results.Json(new MagicLinkRequestedResponse(true, AcceptedMessage), ServerJson.Options, statusCode: StatusCodes.Status202Accepted);
    }
}
