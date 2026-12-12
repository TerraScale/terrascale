using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Stacks;

public sealed class StackOperations(StackBridge bridge, RequestAuth auth, AuditStore audit)
{
    internal async ValueTask<IResult> HandleAsync(HttpContext context, HttpMethod method, object? body, string? action, CancellationToken ct)
    {
        var access = await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), ct);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await DispatchAsync(context, granted.Project.Id, method, body, action, ct),
        };
    }

    private async ValueTask<IResult> DispatchAsync(
        HttpContext context, string projectId, HttpMethod method, object? body, string? action, CancellationToken ct)
    {
        var name = context.Request.RouteValues["stack"]?.ToString();
        var result = await bridge.SendAsync(projectId, name, method, body, ct);
        return result switch
        {
            StackInfo info when action is not null => await audit.RecordedAsync(context,
                Results.Json(info, HostingJson.Options), projectId, action, AuditTargets.Stack, info.Name),
            StackInfo info => Results.Json(info, HostingJson.Options),
            StackList list => Results.Json(list, HostingJson.Options),
            DeletedResponse deleted => await audit.RecordedAsync(context,
                Results.Json(deleted, HostingJson.Options), projectId, AuditActions.StackDeleted, AuditTargets.Stack, deleted.Id),
            HostingError error => RequestAuth.ErrorResult(error.Status, error.Code, error.Message),
        };
    }
}

public sealed class ListStacksEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/stacks");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("List stacks");
        Description("List project deployments with their status and reserved capacity. Requires read access.");
        Produces<StackList>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Get, null, null, cancellationToken);
}

public sealed class GetStackEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/stacks/{stack}");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Get stack");
        Description("Show active and pending revisions, regional health and usage. Requires read access.");
        Produces<StackInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Get, null, null, cancellationToken);
}

public sealed class DeployStackEndpoint(StackOperations operations) : Endpoint<DeployStackRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/stacks/{stack}/deploy");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Deploy stack");
        Description("Deploy a group of containers to dedicated project workers. Requires admin access.");
        Produces<StackInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(DeployStackRequest request, CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Post, request, AuditActions.StackDeployed, cancellationToken);
}

public sealed class RollbackStackEndpoint(StackOperations operations) : Endpoint<RollbackStackRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/stacks/{stack}/rollback");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Roll back stack");
        Description("Activate a previous complete stack revision. Requires admin access.");
        Produces<StackInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(RollbackStackRequest request, CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Post, request, AuditActions.StackRolledBack, cancellationToken);
}

public sealed class DeleteStackEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/stacks/{stack}");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Delete stack");
        Description("Remove the deployment. Operator-managed volumes are retained. Requires admin access.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Delete, null, AuditActions.StackDeleted, cancellationToken);
}
