using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using System.Text.Json;
using TerraScale.Server.Features.Projects.Transfers;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Projects;

public sealed class CreateProjectEndpoint(RequestAuth auth, FeatureGateStore features, ProjectRouter router) : Endpoint<CreateProjectRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Create project");
        Description("Creates a project owned by the signed-in user. Requires a user session.");
        Produces<ProjectInfo>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CreateProjectRequest request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await PlatformFeatures.RunAsync(
                features, PlatformFeatures.Projects, user.UserId, () => CreateAsync(user, request.Name, FirstRunContract.Requested(HttpContext.Request.Headers), cancellationToken), cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required to create projects."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, u.Code, u.Reason),
        };
    }

    private async ValueTask<IResult> CreateAsync(AuthenticatedUser user, string? name, bool firstRun, CancellationToken cancellationToken)
    {
        if (name is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required.");
        }

        var reply = await router.RunAsync(
            new ProjectAuthorityCommand(
                ProjectAuthorityKinds.CreateProject,
                string.Empty,
                user.UserId,
                user.Email,
                Payload: JsonSerializer.SerializeToElement(new ProjectCreatePayload(name, firstRun), ServerJson.Options)),
            cancellationToken);
        return ProjectRouter.ToResult(HttpContext, reply);
    }
}
