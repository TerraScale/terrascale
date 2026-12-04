using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Files;

public sealed class DeleteObjectActionEndpoint(RequestAuth auth, SystemStore systemStore, FileBlobStore blobs) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/files/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        FilesResponse response = session switch
        {
            AuthenticatedUser user => await ScopeAndDeleteAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
        };
        return FilesWorkspace.ToResult(response);
    }

    private async ValueTask<FilesResponse> ScopeAndDeleteAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var signals = await FilesWorkspace.ReadSignalsAsync(HttpContext, cancellationToken);
        var signalProjectId = signals switch
        {
            FilesSignals values => values.ActiveProjectId,
            InvalidSignalPayload => string.Empty,
        };
        var scope = await FilesWorkspace.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            user,
            signalProjectId,
            allowFallback: false,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await ResolveBucketAsync(project, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
            FilesScopeFailure failure => FilesWorkspace.FailureScreen(failure, new FilesToast("error", failure.Message)),
        };
    }

    private async ValueTask<FilesScreen> ResolveBucketAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var bucketName = WebSession.RouteValue(HttpContext, "bucket");
        var key = WebSession.RouteValue(HttpContext, "key");
        var lookup = await systemStore.GetBucketByNameAsync(project.Id, bucketName, cancellationToken);
        return lookup switch
        {
            BucketInfo bucket => await DeleteAsync(project, bucket, key, cancellationToken),
            SystemNotFound notFound => await ReloadAsync(project, string.Empty, new FilesToast("error", notFound.Message), cancellationToken),
            SystemStorageError error => await ReloadAsync(project, bucketName, new FilesToast("error", error.Message), cancellationToken),
        };
    }

    private async ValueTask<FilesScreen> DeleteAsync(ProjectInfo project, BucketInfo bucket, string key, CancellationToken cancellationToken)
    {
        blobs.DeleteObject(project.Id, bucket.Name, key);
        var deleted = await systemStore.DeleteObjectMetadataAsync(bucket.Id, key, cancellationToken);
        var toast = deleted switch
        {
            bool => new FilesToast("ok", $"Deleted '{key}'."),
            SystemNotFound notFound => new FilesToast("error", notFound.Message),
            SystemStorageError error => new FilesToast("error", error.Message),
        };
        return await ReloadAsync(project, bucket.Name, toast, cancellationToken);
    }

    private ValueTask<FilesScreen> ReloadAsync(ProjectInfo project, string bucketName, FilesToast toast, CancellationToken cancellationToken) =>
        FilesWorkspace.LoadScreenAsync(
            systemStore,
            project,
            bucketName,
            FilesWorkspace.QueryPrefix(HttpContext),
            toast,
            resetForm: false,
            cancellationToken);
}
