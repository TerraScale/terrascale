using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Containers;

public sealed class GetContainerUsageEndpoint(RequestAuth auth, TimeProvider time, ContainerUsageStore? store = null)
    : Endpoint<ContainerUsageRequest, IResult>
{
    public const int MaxHours = 31 * 24;
    public const int DefaultHours = 24;

    public override void Configure()
    {
        Get("/projects/{projectId}/containers/usage");
        AuthenticateInHandler();
        Tags("Containers");
        Summary("Get container usage");
        Description($"Returns reconciled hourly container usage for a project from operator usage exports: CPU time, memory time, network bytes and sampling coverage per UTC hour. Each hour is final, provisional or missing, and coverage flags gaps, unmetered networking, unattributed usage and conflicting attribution. When the operator configures rates, an estimate in that currency is included; it is never charged. The window spans at most {MaxHours} hours. Requires the project owner's user session; API keys are rejected.");
        Produces<ContainerUsageResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(ContainerUsageRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await QueryAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> QueryAsync(ProjectInfo project, ContainerUsageRequest request, CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(HttpContext.Response);
        if (store is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Container usage");
        }

        var window = Window(request, time.GetUtcNow());
        if (window is null)
        {
            return new ApiBadRequest(
                $"from and to must be hour-aligned UTC ISO 8601 times such as 2026-12-01T00:00:00Z, with from before to and at most {MaxHours} hours apart.",
                "invalid_range");
        }

        return await store.QueryAsync(project.Id.ToLowerInvariant(), window.Value.From, window.Value.To, cancellationToken) switch
        {
            ContainerUsageResponse response => Results.Json(response with { ProjectId = project.Id }, ServerJson.Options),
            ContainerUsageUnavailable unavailable => new ApiServiceUnavailable(unavailable.Message, "usage_source_unavailable"),
        };
    }

    public static (long From, long To)? Window(ContainerUsageRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        var currentHour = now.ToUnixTimeMilliseconds() / ContainerUsageSource.HourMs * ContainerUsageSource.HourMs;
        long? to = request.To is null ? currentHour : Hour(request.To);
        if (to is not { } end)
        {
            return null;
        }

        long? from = request.From is null ? end - (DefaultHours * ContainerUsageSource.HourMs) : Hour(request.From);
        return from is { } start && start >= 0 && start < end && end - start <= MaxHours * ContainerUsageSource.HourMs
            ? (start, end)
            : null;
    }

    private static long? Hour(string value) =>
        DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            && parsed.ToUnixTimeMilliseconds() is var ms and >= 0
            && ms % ContainerUsageSource.HourMs == 0
            ? ms
            : null;
}
