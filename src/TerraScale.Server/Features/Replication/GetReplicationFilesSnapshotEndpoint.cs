using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Replication;

public sealed record GetReplicationFilesSnapshotRequest(
    int? Phase = null,
    string? AfterBucketId = null,
    string? AfterKey = null,
    int? Limit = null);

public sealed class GetReplicationFilesSnapshotEndpoint(
    PeerAuth peerAuth,
    FileCatalogStore fileCatalog,
    ReplicationWireMetrics metrics) : Endpoint<GetReplicationFilesSnapshotRequest, IResult>
{
    private const int DefaultLimit = 500;
    private const int MaxLimit = 1000;

    public override void Configure()
    {
        Get("/internal/replication/files/snapshot");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<FileSnapshotPageResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(GetReplicationFilesSnapshotRequest request, CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ListAsync(request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(GetReplicationFilesSnapshotRequest request, CancellationToken cancellationToken)
    {
        var phase = request.Phase ?? (int)FileSnapshotPhase.ProjectTombstones;
        if (phase is < (int)FileSnapshotPhase.ProjectTombstones or > (int)FileSnapshotPhase.Done)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_phase", $"Unknown snapshot phase {phase}.");
        }

        var cursor = new FileSnapshotCursor((FileSnapshotPhase)phase, request.AfterBucketId ?? string.Empty, request.AfterKey ?? string.Empty);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var outcome = await fileCatalog.ListSnapshotPageAsync(cursor, limit, cancellationToken);
        return outcome switch
        {
            FileSnapshotPage page => ReplicationPayloadResult.Create(
                HttpContext,
                new FileSnapshotPageResponse(page.Items, page.CatalogId, page.Horizon, page.Next.Phase, page.Next.AfterBucketId, page.Next.AfterKey),
                ReplicationWireKind.Pull,
                metrics),
            FileCatalogStorageError error => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", error.Message),
        };
    }
}
