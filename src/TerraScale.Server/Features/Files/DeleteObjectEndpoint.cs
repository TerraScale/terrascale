using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class DeleteObjectEndpoint(
    RequestAuth auth,
    FileCatalogStore catalog,
    FileObjectService files,
    PlatformEventBus events,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("Delete object");
        Description("Deletes an object by key. Requires the write scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var key = DatabaseAccess.RouteValue(HttpContext, "key");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ResolveAndDeleteAsync(granted.Project.Id, bucketName, key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndDeleteAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var bucket = await catalog.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            FileBucketRecord rec => await DeleteAsync(projectId, rec, key, cancellationToken),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, FileBucketRecord bucket, string key, CancellationToken cancellationToken)
    {
        if (key.Length == 0)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", "Object key is required.");
        }

        var del = await catalog.DeleteObjectAsync(bucket.Id, key, ObjectHttp.WriteConditions(HttpContext.Request), cancellationToken);
        return del switch
        {
            DeletedObjectResult deleted => CompleteDelete(projectId, bucket.Name, deleted.Key),
            FileCatalogPreconditionFailed failed => RequestAuth.ErrorResult(StatusCodes.Status412PreconditionFailed, "precondition_failed", failed.Message),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult CompleteDelete(string projectId, string bucketName, string key)
    {
        files.SignalJobs();
        events.Publish(new FileDeletedEvent(projectId, bucketName, key, timeProvider.GetUtcNow()));
        return Results.Json(new DeletedResponse(key), ServerJson.Options);
    }
}
