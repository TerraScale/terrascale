using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class DeleteBucketEndpoint(
    RequestAuth auth,
    FileCatalogStore catalog,
    FileObjectService files,
    AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/buckets/{bucket}");
        Alias("/buckets/{bucket}");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("Delete bucket");
        Description("Deletes a bucket and every object in it. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucket = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await DeleteAsync(granted.Project.Id, bucket, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, string bucket, CancellationToken cancellationToken)
    {
        var res = await catalog.DeleteBucketAsync(projectId, bucket, cancellationToken);
        return res switch
        {
            DeletedBucketResult deleted => await RecordAndRespondAsync(projectId, deleted),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> RecordAndRespondAsync(string projectId, DeletedBucketResult deleted)
    {
        files.SignalJobs();
        return await audit.RecordedAsync(
            HttpContext,
            Results.Json(new DeletedResponse(deleted.Name), ServerJson.Options),
            projectId,
            AuditActions.BucketDeleted,
            AuditTargets.Bucket,
            deleted.Name);
    }
}
