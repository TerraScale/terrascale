using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Transfers;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed record InternalProjectListQuery(string? Owner = null, int? Limit = null, string? Cursor = null);

public sealed record InternalCreateProjectRequest(string? Owner, string? Name);

public sealed class InternalProjectHelper(PeerAuth peerAuth, SystemStore systemStore)
{
    internal ValueTask<IResult> WithPeerAsync(
        HttpContext context,
        Func<CancellationToken, ValueTask<IResult>> handle,
        CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(context);
        return peerAuth.Verify(context) switch
        {
            PeerUnauthorized denied => ValueTask.FromResult(PeerAuth.UnauthorizedResult(denied)),
            PeerRefused refused => ValueTask.FromResult(PeerAuth.RefusedResult(refused)),
            PeerAuthorized => handle(cancellationToken),
        };
    }

    internal ValueTask<AuthUserByEmailOutcome> ResolveOwnerAsync(string owner, CancellationToken cancellationToken)
    {
        var trimmed = owner.Trim();
        return trimmed.Contains('@', StringComparison.Ordinal)
            ? systemStore.FindUserByEmailAsync(trimmed, cancellationToken)
            : systemStore.GetConsoleUserAsync(trimmed, cancellationToken);
    }

    internal async ValueTask<IResult> WithProjectOwnerAsync(
        string projectId,
        Func<ProjectInfo, string, CancellationToken, ValueTask<IResult>> handle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "projectId is required.");
        }

        var found = await systemStore.GetProjectFreshAsync(projectId, cancellationToken);
        return found switch
        {
            ProjectInfo project => await ResolveEmailAndHandleAsync(project, handle, cancellationToken),
            SystemNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", missing.Message),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }

    private async ValueTask<IResult> ResolveEmailAndHandleAsync(
        ProjectInfo project,
        Func<ProjectInfo, string, CancellationToken, ValueTask<IResult>> handle,
        CancellationToken cancellationToken)
    {
        var owner = await systemStore.GetConsoleUserAsync(project.OwnerId, cancellationToken);
        return owner switch
        {
            UserInfo user => await handle(project, user.Email, cancellationToken),
            UserNotFound => await handle(project, string.Empty, cancellationToken),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }
}

public sealed class InternalListProjectsEndpoint(InternalProjectHelper helper, SystemStore systemStore)
    : Endpoint<InternalProjectListQuery, IResult>
{
    public override void Configure()
    {
        Get("/internal/projects");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ProjectListResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(InternalProjectListQuery request, CancellationToken cancellationToken) =>
        helper.WithPeerAsync(HttpContext, token => ListAsync(request, token), cancellationToken);

    private async ValueTask<IResult> ListAsync(InternalProjectListQuery request, CancellationToken cancellationToken) =>
        CursorPagination.Parse(request.Limit, request.Cursor) switch
        {
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            PageRequest page when !string.IsNullOrWhiteSpace(request.Owner) => await ListForOwnerAsync(request.Owner, page, cancellationToken),
            PageRequest page => await FormatPageAsync(await systemStore.ListAllProjectsAsync(page, cancellationToken)),
        };

    private async ValueTask<IResult> ListForOwnerAsync(string owner, PageRequest page, CancellationToken cancellationToken) =>
        await helper.ResolveOwnerAsync(owner, cancellationToken) switch
        {
            UserInfo user => await FormatPageAsync(await systemStore.ListProjectsAsync(user.Id, page, cancellationToken)),
            UserNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "owner_not_found", $"Owner '{owner.Trim()}' not found."),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };

    private static ValueTask<IResult> FormatPageAsync(ProjectPageOutcome outcome) =>
        ValueTask.FromResult(outcome switch
        {
            ItemPage<ProjectInfo> projects => Results.Json(new ProjectListResponse(projects.Items, projects.NextCursor), ServerJson.Options),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        });
}

public sealed class InternalCreateProjectEndpoint(InternalProjectHelper helper, ProjectRouter router, AuditStore audit)
    : Endpoint<InternalCreateProjectRequest, IResult>
{
    public override void Configure()
    {
        Post("/internal/projects");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ProjectInfo>(StatusCodes.Status201Created);
    }

    public override ValueTask<IResult> HandleAsync(InternalCreateProjectRequest request, CancellationToken cancellationToken) =>
        helper.WithPeerAsync(HttpContext, token => CreateAsync(request, token), cancellationToken);

    private async ValueTask<IResult> CreateAsync(InternalCreateProjectRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Owner))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "owner is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required.");
        }

        return await helper.ResolveOwnerAsync(request.Owner, cancellationToken) switch
        {
            UserInfo owner => await ExecuteCreateAsync(owner, request.Name, cancellationToken),
            UserNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "owner_not_found", $"Owner '{request.Owner.Trim()}' not found."),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }

    private async ValueTask<IResult> ExecuteCreateAsync(UserInfo owner, string name, CancellationToken cancellationToken)
    {
        var reply = await router.RunAsync(
            new ProjectAuthorityCommand(
                ProjectAuthorityKinds.CreateProject,
                string.Empty,
                owner.Id,
                owner.Email,
                Payload: JsonSerializer.SerializeToElement(new ProjectCreatePayload(name, false), ServerJson.Options)),
            cancellationToken);
        var result = ProjectRouter.ToResult(HttpContext, reply);
        if (reply.Status == StatusCodes.Status201Created && ProjectRouter.Read<ProjectInfo>(reply) is { } created)
        {
            return await audit.RecordedOperatorAsync(
                HttpContext,
                result,
                created.Id,
                AuditActions.ProjectCreated,
                AuditTargets.Project,
                created.Id,
                InternalOAuthHelper.Operator(HttpContext).Actor);
        }

        return result;
    }
}

public sealed class InternalRenameProjectEndpoint(InternalProjectHelper helper, ProjectRouter router, AuditStore audit)
    : Endpoint<UpdateProjectRequest, IResult>
{
    public override void Configure()
    {
        Patch("/internal/projects/{projectId}");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ProjectInfo>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(UpdateProjectRequest request, CancellationToken cancellationToken) =>
        helper.WithPeerAsync(
            HttpContext,
            token => RenameAsync(AuthHttp.RouteValue(HttpContext, "projectId"), request.Name, token),
            cancellationToken);

    private ValueTask<IResult> RenameAsync(string projectId, string? name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return ValueTask.FromResult(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required."));
        }

        return helper.WithProjectOwnerAsync(
            projectId,
            async (project, ownerEmail, token) =>
            {
                var reply = await router.RunAsync(
                    new ProjectAuthorityCommand(
                        ProjectAuthorityKinds.RenameProject,
                        string.Empty,
                        project.OwnerId,
                        ownerEmail,
                        project.Id,
                        Payload: JsonSerializer.SerializeToElement(new ProjectRenamePayload(name), ServerJson.Options)),
                    token);
                var result = ProjectRouter.ToResult(HttpContext, reply);
                if (reply.Status == StatusCodes.Status200OK && ProjectRouter.Read<ProjectInfo>(reply) is { } renamed)
                {
                    return await audit.RecordedOperatorAsync(
                        HttpContext,
                        result,
                        renamed.Id,
                        AuditActions.ProjectUpdated,
                        AuditTargets.Project,
                        renamed.Id,
                        InternalOAuthHelper.Operator(HttpContext).Actor);
                }

                return result;
            },
            cancellationToken);
    }
}

public sealed class InternalDeleteProjectEndpoint(InternalProjectHelper helper, ProjectRouter router)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/internal/projects/{projectId}");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        helper.WithPeerAsync(
            HttpContext,
            token => helper.WithProjectOwnerAsync(
                AuthHttp.RouteValue(HttpContext, "projectId"),
                async (project, ownerEmail, ct) =>
                {
                    var reply = await router.RunAsync(
                        new ProjectAuthorityCommand(
                            ProjectAuthorityKinds.DeleteProject,
                            string.Empty,
                            project.OwnerId,
                            ownerEmail,
                            project.Id),
                        ct);
                    return ProjectRouter.ToResult(HttpContext, reply);
                },
                token),
            cancellationToken);
}
