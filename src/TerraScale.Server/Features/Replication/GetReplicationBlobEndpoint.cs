using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class GetReplicationBlobEndpoint(PeerAuth peerAuth, FileBlobStore blobs) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/replication/blobs/{projectId}/{bucket}/{*key}");
        AuthenticateInHandler();
        Tags("Replication");
        Produces(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return ValueTask.FromResult(auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerAuthorized => Read(),
        });
    }

    private IResult Read()
    {
        var projectId = RouteValue("projectId");
        var bucket = RouteValue("bucket");
        var key = RouteValue("key");
        var opened = blobs.OpenRead(projectId, bucket, key);
        return opened switch
        {
            Stream stream => Results.File(stream, "application/octet-stream"),
            BlobNotFound => PeerAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", $"Object '{key}' not found."),
            BlobInvalidKey invalid => PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            BlobIoFailure io => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
        };
    }

    private string RouteValue(string name) =>
        HttpContext.Request.RouteValues.TryGetValue(name, out var value) && value?.ToString() is { } text ? text : string.Empty;
}
