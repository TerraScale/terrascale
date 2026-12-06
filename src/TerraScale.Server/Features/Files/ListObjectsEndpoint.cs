using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class ListObjectsEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/buckets/{bucket}/objects");
        Alias("/buckets/{bucket}/objects");
        AuthenticateInHandler();
        Tags("Files");
        Produces<ObjectListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ValidateAsync(granted.Project.Id, bucketName, cancellationToken),
        };
    }

    private async ValueTask<IResult> ValidateAsync(string projectId, string bucketName, CancellationToken cancellationToken)
    {
        var query = HttpContext.Request.Query;
        if (query["prefix"].Count > 1)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "prefix may be given at most once.");
        }

        var prefix = ObjectKeys.ValidatePrefix(query["prefix"].ToString());
        var page = CursorPagination.Parse(HttpContext.Request);
        return (prefix, page) switch
        {
            (InvalidObjectKey invalid, _) => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            (ValidObjectKey, PageRequestInvalid invalid) => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            (ValidObjectKey valid, PageRequest request) => await ResolveAndListAsync(projectId, bucketName, valid.Value, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndListAsync(
        string projectId,
        string bucketName,
        string prefix,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var bucket = await systemStore.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await ListAsync(info.Id, prefix, page, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ListAsync(string bucketId, string prefix, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListObjectsAsync(bucketId, prefix.Length > 0 ? prefix : null, page, cancellationToken);
        return res switch
        {
            ObjectPage listed => Results.Json(new ObjectListResponse(listed.Items, listed.NextCursor), ServerJson.Options),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
