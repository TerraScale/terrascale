using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ExportMeWithoutBodyEndpoint(RequestAuth auth, AccountStepUp stepUp, TimeProvider timeProvider, AccountExportBuilder exporter)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(ExportMeEndpoint.ExportRoute);
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Export account data without a step-up body");
        Description(ExportMeEndpoint.Purpose + "Carries no step-up, so it only succeeds for an account without a password or two-factor whose session signed in during the last 10 minutes; use POST with the step-up body otherwise. " + AccountStepUpHttp.Summary);
        Produces<AccountExport>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountStepUpHttp.WithStepUpAsync(auth, stepUp, timeProvider, HttpContext, new AccountStepUpRequest(), user => ExportMeEndpoint.ExportAsync(HttpContext, exporter, user, cancellationToken), cancellationToken);
}
