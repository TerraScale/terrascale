using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.ContainerDeployments;

public sealed record InternalContainerStateResponse(string ProjectId, bool Enabled, string? Reason = null);

public sealed class InternalContainerStateEndpoint(
    InternalProjectHelper helper,
    SystemStore systemStore,
    PlatformProductAccess products) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/projects/{projectId}/containers/enabled");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<InternalContainerStateResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        helper.WithPeerAsync(HttpContext, async token =>
        {
            var projectId = TerraScale.Server.Features.Databases.DatabaseAccess.RouteValue(HttpContext, "projectId");
            if (string.IsNullOrWhiteSpace(projectId))
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "projectId is required.");
            }

            return await systemStore.GetProjectFreshAsync(projectId, token) switch
            {
                SystemNotFound => Results.Json(
                    new InternalContainerStateResponse(projectId, false, "project_deleted"),
                    ServerJson.Options),
                SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
                ProjectInfo project => await products.GrantsAsync(project.OwnerId, token) switch
                {
                    ProductGrants grants when grants.Containers => Results.Json(
                        new InternalContainerStateResponse(project.Id, true),
                        ServerJson.Options),
                    ProductGrants => Results.Json(
                        new InternalContainerStateResponse(project.Id, false, "feature_disabled"),
                        ServerJson.Options),
                    SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
                },
            };
        }, cancellationToken);
}
