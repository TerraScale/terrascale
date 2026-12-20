using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Replication;

public sealed record GetReplicationFilesOpLogRequest(
    long? AfterSeq = null,
    int? Limit = null,
    string? Node = null);

public sealed class GetReplicationFilesOpLogEndpoint(
    PeerAuth peerAuth,
    FileCatalogStore fileCatalog,
    ReplicationCoordinator coordinator,
    ReplicationWireMetrics metrics) : Endpoint<GetReplicationFilesOpLogRequest, IResult>
{
    private const int DefaultLimit = 200;
    private const int MaxLimit = 500;

    public override void Configure()
    {
        Get("/internal/replication/files/oplog");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<FileOpLogPageResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(GetReplicationFilesOpLogRequest request, CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ListAsync(request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(GetReplicationFilesOpLogRequest request, CancellationToken cancellationToken)
    {
        var afterSeq = Math.Max(0L, request.AfterSeq ?? 0L);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        if (request.Node is { Length: > 0 } node)
        {
            var acked = await fileCatalog.RecordPeerAckAsync(node, afterSeq, cancellationToken);
            if (acked is FileCatalogStorageError ackError)
            {
                return PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", ackError.Message);
            }

            coordinator.NoteFilesPulled(node, afterSeq);
        }

        var outcome = await fileCatalog.ListOpLogPageAsync(afterSeq, limit + 1, request.Node is not { Length: > 0 }, cancellationToken);
        return outcome switch
        {
            FileOpLogPage page => BuildResponse(page, afterSeq, limit),
            FileCatalogStorageError error => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", error.Message),
        };
    }

    private ReplicationPayloadResult BuildResponse(FileOpLogPage page, long afterSeq, int limit)
    {
        var hasMore = page.Items.Count > limit;
        IReadOnlyList<FileOpLogRecord> items = hasMore ? [.. page.Items.Take(limit)] : page.Items;
        var lastSeq = items.Count > 0 ? items[^1].Seq : afterSeq;
        return ReplicationPayloadResult.Create(
            HttpContext,
            new FileOpLogPageResponse(items, page.CatalogId, page.HeadSeq, page.HeadHlc, page.OldestSeq, page.AfterSeqHlc, page.ClockHlc, lastSeq, hasMore),
            ReplicationWireKind.Pull,
            metrics);
    }
}
