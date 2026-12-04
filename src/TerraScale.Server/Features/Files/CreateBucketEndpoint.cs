using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class CreateBucketEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<CreateBucketRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/buckets");
        AuthenticateInHandler();
        Tags("Files");
        Produces<BucketInfo>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CreateBucketRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await CreateAsync(projectId, request.Name, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateBucketAsync(projectId, name, cancellationToken);
        return res switch
        {
            BucketInfo b => Results.Json(b, ServerJsonContext.Default.BucketInfo, statusCode: StatusCodes.Status201Created),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
