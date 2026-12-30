using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Errors;

public sealed class InternalErrorsEndpoint(
    ErrorRecorder recorder,
    TelemetryConfig telemetry,
    IServiceProvider services) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/errors");
        AuthenticateInHandler();
        Tags("Health");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ErrorReport>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (!Authorized())
        {
            return ValueTask.FromResult<IResult>(RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Peer or console credentials are required."));
        }

        return ValueTask.FromResult<IResult>(Results.Json(recorder.CreateReport(telemetry.Release), ServerJson.Options, statusCode: StatusCodes.Status200OK));
    }

    private bool Authorized()
    {
        if (services.GetService<PeerAuth>() is { } peerAuth && peerAuth.Verify(HttpContext) is PeerAuthorized)
        {
            return true;
        }

        return services.GetService<DashboardOptions>() is { } dashboard && dashboard.IsConsoleInternal(HttpContext);
    }
}
