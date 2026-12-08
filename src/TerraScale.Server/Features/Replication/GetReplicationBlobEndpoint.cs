using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Files;

namespace TerraScale.Server.Features.Replication;

public sealed class GetReplicationBlobEndpoint(
    PeerAuth peerAuth,
    FileObjectService files,
    ReplicationWireMetrics metrics) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/replication/blobs/{projectId}/{bucket}/{*key}");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ReadAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAsync(CancellationToken cancellationToken)
    {
        var projectId = RouteValue("projectId");
        var bucket = RouteValue("bucket");
        var key = RouteValue("key");
        var opened = await files.OpenReadWithHeadAsync(projectId, bucket, key, ReplicationCompression.SniffLength, cancellationToken);
        return opened switch
        {
            OpenedFileBlob blob => Stream(blob),
            FileBlobNotFound => PeerAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", $"Object '{key}' not found."),
            FileBlobInvalidKey invalid => PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            FileBlobIoFailure io => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
        };
    }

    private ReplicationStreamResult Stream(OpenedFileBlob blob)
    {
        var compress = ReplicationCompression.AcceptsZstd(HttpContext.Request.Headers.AcceptEncoding)
            && ReplicationCompression.ShouldCompress(blob.Length)
            && !ReplicationCompression.IsIncompressibleContentType(ReplicationCompression.SniffContentType(blob.Head));
        return new ReplicationStreamResult(blob.Content, blob.Length, compress, ReplicationWireKind.Blob, metrics, blob);
    }

    private string RouteValue(string name) =>
        HttpContext.Request.RouteValues.TryGetValue(name, out var value) && value?.ToString() is { } text ? text : string.Empty;
}
