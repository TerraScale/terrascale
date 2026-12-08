using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Replication;

public sealed record GetReplicationFilesOpLogRequest(
    long? AfterHlc = null,
    long? AfterSeq = null,
    int? Limit = null);

public sealed class GetReplicationFilesOpLogEndpoint(
    PeerAuth peerAuth,
    FileCatalogStore fileCatalog,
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
        var afterHlc = Math.Max(0L, request.AfterHlc ?? 0L);
        var afterSeq = Math.Max(0L, request.AfterSeq ?? 0L);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var outcome = await fileCatalog.ListOpLogSinceHlcAsync(afterHlc, afterSeq, limit + 1, cancellationToken);
        return outcome switch
        {
            IReadOnlyList<FileOpLogRecord> rows => BuildResponse(rows, afterHlc, afterSeq, limit),
            FileCatalogStorageError error => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", error.Message),
        };
    }

    private ReplicationPayloadResult BuildResponse(IReadOnlyList<FileOpLogRecord> rows, long afterHlc, long afterSeq, int limit)
    {
        var hasMore = rows.Count > limit;
        IReadOnlyList<FileOpLogRecord> items = hasMore ? [.. rows.Take(limit)] : rows;
        var lastHlc = items.Count > 0 ? items[^1].Hlc : afterHlc;
        var lastSeq = items.Count > 0 ? items[^1].Seq : afterSeq;
        return ReplicationPayloadResult.Create(
            HttpContext,
            new FileOpLogPageResponse(items, lastHlc, lastSeq, hasMore),
            ReplicationWireKind.Pull,
            metrics);
    }
}
