using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class PreviewMemberRemovalEndpoint(MemberRemovalPlanner planner) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/members/{userId}/removal-preview");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Preview project member removal");
        Description("Returns, with removed=false, exactly what DELETE /projects/{projectId}/members/{userId} with the same ?keep=id1,id2 would return now: the credential counts, every credential the removal would revoke and every credential it would keep. It changes nothing. It takes the same keep list, applies the same validation and the same permissions as the removal, and returns 404 when there is nothing to remove.");
        Produces<RemovedProjectMemberResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        MemberRemovalPlanner.Preview(await planner.PlanAsync(HttpContext, cancellationToken));
}
