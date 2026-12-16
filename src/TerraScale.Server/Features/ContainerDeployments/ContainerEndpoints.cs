using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.ContainerDeployments;

internal static class ContainerEndpointSupport
{
    internal const string Tag = "Containers";

    internal static IResult Error(ContainerError error) =>
        RequestAuth.ErrorResult(error.Status, error.Code, error.Message);

    internal static async ValueTask<IResult> AuthorizedAsync(
        HttpContext context,
        RequestAuth auth,
        SystemStore systemStore,
        ContainerReleases? containers,
        Func<ContainerReleases, string, ValueTask<IResult>> handle,
        CancellationToken cancellationToken)
    {
        if (containers is null)
        {
            return Error(ContainerError.Disabled());
        }

        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        return await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, context, projectId, cancellationToken) switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await handle(containers, granted.Project.Id),
        };
    }

    internal static async ValueTask<IResult> ReleaseAsync(
        HttpContext context,
        AuditStore audit,
        string projectId,
        string service,
        string action,
        ContainerReleaseOutcome outcome) =>
        outcome switch
        {
            ContainerReleaseAccepted { Replayed: true } replay => Results.Json(replay, ServerJson.Options),
            ContainerReleaseAccepted accepted => await audit.RecordedAsync(
                context,
                Results.Json(accepted, ServerJson.Options, statusCode: StatusCodes.Status202Accepted),
                projectId,
                action,
                AuditTargets.Container,
                service,
                AuditStore.Details(
                    ("version", accepted.Version.ToString(CultureInfo.InvariantCulture)),
                    ("image", accepted.Service.Requested?.Image))),
            ContainerError error => Error(error),
        };

    internal static string? IdempotencyKey(HttpContext context) =>
        context.Request.Headers[ContainerReleases.IdempotencyHeader] is { Count: 1 } values ? values[0] : null;
}

public sealed class ListContainersEndpoint(RequestAuth auth, SystemStore systemStore, ContainerReleases? containers = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/containers");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("List container services");
        Description("Lists the project's operator-approved container services with their requested and active releases. Requires the project owner's user session; API keys are rejected.");
        Produces<ContainerServiceList>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
            await service.ListAsync(projectId, cancellationToken) switch
            {
                ContainerServiceList list => Results.Json(list, ServerJson.Options),
                ContainerError error => ContainerEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class GetContainerEndpoint(RequestAuth auth, SystemStore systemStore, ContainerReleases? containers = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/containers/{service}");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("Get container service status");
        Description("Returns the requested release, the release the operator reports as active, the rollout state and recent release history. Requires the project owner's user session; API keys are rejected.");
        Produces<ContainerServiceDetail>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
            await service.GetAsync(projectId, DatabaseAccess.RouteValue(HttpContext, "service"), PlatformProductMiddleware.CanShowRegistry(HttpContext), cancellationToken) switch
            {
                ContainerServiceDetail detail => Results.Json(detail, ServerJson.Options),
                ContainerError error => ContainerEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class DeployContainerEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit, ContainerReleases? containers = null)
    : Endpoint<ContainerDeployRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/containers/{service}/deploy");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("Request a container release");
        Description("Records a new requested release for an operator-approved service. The image must belong to the approved repository and be pinned by sha256 digest, expectedVersion must equal the current requested version (0 before the first release), and an Idempotency-Key header is required. The release becomes active only after the operator applies it. Requires the project owner's user session; API keys are rejected.");
        Produces<ContainerReleaseAccepted>(StatusCodes.Status202Accepted);
        Produces<ContainerReleaseAccepted>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status422UnprocessableEntity);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(ContainerDeployRequest request, CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
        {
            var name = DatabaseAccess.RouteValue(HttpContext, "service");
            var outcome = await service.DeployAsync(projectId, name, ContainerEndpointSupport.IdempotencyKey(HttpContext), request, cancellationToken);
            return await ContainerEndpointSupport.ReleaseAsync(HttpContext, audit, projectId, name, AuditActions.ContainerDeployRequested, outcome);
        }, cancellationToken);
}

public sealed class RollbackContainerEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit, ContainerReleases? containers = null)
    : Endpoint<ContainerRollbackRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/containers/{service}/rollback");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("Request a container rollback");
        Description("Records a new requested release that reuses the image of an earlier release the operator reported as active: toVersion, or the newest one before the active release. expectedVersion must equal the current requested version and an Idempotency-Key header is required. Requires the project owner's user session; API keys are rejected.");
        Produces<ContainerReleaseAccepted>(StatusCodes.Status202Accepted);
        Produces<ContainerReleaseAccepted>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status422UnprocessableEntity);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(ContainerRollbackRequest request, CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
        {
            var name = DatabaseAccess.RouteValue(HttpContext, "service");
            var outcome = await service.RollbackAsync(projectId, name, ContainerEndpointSupport.IdempotencyKey(HttpContext), request, cancellationToken);
            return await ContainerEndpointSupport.ReleaseAsync(HttpContext, audit, projectId, name, AuditActions.ContainerRollbackRequested, outcome);
        }, cancellationToken);
}

public sealed class GetRegistryEndpoint(RequestAuth auth, SystemStore systemStore, ContainerReleases? containers = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/containers/{service}/registry");
        AuthenticateInHandler();
        Tags(ContainerEndpointSupport.Tag);
        Summary("List container image tags and storage");
        Description("Returns the repository, tags, image sizes and unique bytes stored for an approved service. Requires the project owner's session.");
        Produces<RegistrySummary>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ContainerEndpointSupport.AuthorizedAsync(HttpContext, auth, systemStore, containers, async (service, projectId) =>
            await service.GetAsync(projectId, DatabaseAccess.RouteValue(HttpContext, "service"), true, cancellationToken) switch
            {
                ContainerServiceDetail { Registry: { } summary } => Results.Json(summary, ServerJson.Options),
                ContainerServiceDetail => RequestAuth.ErrorResult(404, "registry_disabled", "This service has no TerraScale registry."),
                ContainerError error => ContainerEndpointSupport.Error(error),
            }, cancellationToken);
}
